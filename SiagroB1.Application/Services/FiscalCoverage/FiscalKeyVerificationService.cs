using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.FiscalCoverage;

public enum FiscalKeyVerification { Verified, NotFound, NotAuthorized, NoKey }

/// <summary>
/// Confere no TaxPlus a chave da nota de venda informada à mão (GAC-1226 §5.3): o vínculo dela fica <c>Pending</c> até a
/// chave ser confirmada como autorizada. Grava só <see cref="SalesInvoice.FiscalKeyVerifiedAt"/>; quem ativa o vínculo é o
/// interceptor da cobertura. Só em SAPB1 com a cobertura ligada e com o add-on TaxPlus (<c>taxPlus</c> nulo sem ele).
/// Nunca consulta por período: uma chamada por chave.
/// </summary>
public class FiscalKeyVerificationService(
    AppDbContext context,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<FiscalKeyVerificationService> logger,
    ITaxPlusApiClient? taxPlus = null)
{
    public const string AddonRequiredMessage = "A conferência da chave exige o add-on TaxPlus.";
    public const string ApiUnavailableMessage = "Não foi possível consultar o TaxPlus agora. Tente novamente em instantes.";

    /// <summary>Documentos conferidos por rodada da sincronização.</summary>
    public const int RoundLimit = 20;

    /// <summary>Dos 20 de cada rodada, os mais recentes que sempre entram; o resto gira pelo minuto da rodada.</summary>
    private const int NewestPerRound = 10;

    private const int AccessKeyLength = 44;

    /// <summary>
    /// A ação "Conferir chave". Não conferido (chave não encontrada, não autorizada, documento sem chave) é resposta, não
    /// erro; falha da API vira recusa de negócio.
    /// </summary>
    public async Task<FiscalKeyVerification> VerifyAsync(Guid invoiceKey, CancellationToken ct)
    {
        await FiscalCoverageManualGuard.SettingsAsync(context, configuration);
        if (taxPlus is null)
            throw new DefaultException(AddonRequiredMessage);

        var invoice = await context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == invoiceKey, ct)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");
        if (invoice.SapDraftEntry != null)
            throw new DefaultException("A nota deste documento foi emitida pelo Siagro: a situação dela vem do add-on fiscal, não da chave.");

        try
        {
            return await VerifyAsync(taxPlus, invoice, ct);
        }
        catch (TaxPlusApiException e)
        {
            logger.LogWarning(e, "Conferência da chave do documento {Key} no TaxPlus falhou.", invoiceKey);
            throw new DefaultException(e.Transient ? ApiUnavailableMessage : $"O TaxPlus recusou a conferência da chave: {e.Message}");
        }
    }

    /// <summary>
    /// Passo da rodada da sincronização: confere os documentos pendentes mais recentes. Nunca derruba a rodada: falha
    /// transitória da API encerra o passo (a API está fora para todos; a próxima rodada tenta de novo), falha definitiva de
    /// uma chave só pula a nota.
    /// </summary>
    public async Task VerifyPendingAsync(CancellationToken ct)
    {
        if (taxPlus is null || await FiscalCoverageManualGuard.TrySettingsAsync(context, configuration) is null)
            return;

        foreach (var key in await RoundKeysAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var invoice = await context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == key, ct);
                if (invoice is not null)
                    await VerifyAsync(taxPlus, invoice, ct);
            }
            catch (TaxPlusApiException e) when (e.Transient)
            {
                logger.LogWarning(e, "TaxPlus indisponível: a conferência das chaves das notas informadas à mão fica para a próxima rodada.");
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Falha ao conferir a chave do documento de saída {Key}.", key);
                // Contexto com entidade suja não serve para os próximos.
                context.ChangeTracker.Clear();
            }
        }
    }

    private async Task<FiscalKeyVerification> VerifyAsync(ITaxPlusApiClient api, SalesInvoice invoice, CancellationToken ct)
    {
        var accessKey = invoice.ChaveNFe;
        if (accessKey is not { Length: AccessKeyLength } || !accessKey.All(char.IsAsciiDigit))
            return FiscalKeyVerification.NoKey;
        if (invoice.FiscalKeyVerifiedAt != null)
            return FiscalKeyVerification.Verified;

        var document = await api.GetDocumentByKeyAsync(accessKey, ct);
        if (document is null || !string.Equals(document.AccessKey, accessKey, StringComparison.Ordinal))
            return FiscalKeyVerification.NotFound;
        if (document.StatusId != TaxPlusStatus.Authorized)
            return FiscalKeyVerification.NotAuthorized;

        // A chave pode ter sido trocada enquanto a API respondia: só vale a que foi conferida.
        await context.Entry(invoice).ReloadAsync(ct);
        if (!string.Equals(invoice.ChaveNFe, accessKey, StringComparison.Ordinal))
            return FiscalKeyVerification.NotFound;

        invoice.FiscalKeyVerifiedAt = clock.GetLocalNow().DateTime;
        await context.SaveChangesAsync(ct);
        return FiscalKeyVerification.Verified;
    }

    /// <summary>
    /// Até <see cref="RoundLimit"/> documentos com vínculo <c>Pending</c>, sem esboço do Siagro e com chave de 44 dígitos,
    /// os mais recentes primeiro. Sem coluna de tentativa, a nota que o TaxPlus não acha não pode tomar a vaga das outras
    /// para sempre: acima do limite, as <see cref="NewestPerRound"/> mais novas sempre entram e as demais giram pelo minuto
    /// da rodada.
    /// </summary>
    private async Task<List<Guid>> RoundKeysAsync(CancellationToken ct)
    {
        var candidates = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Status == FiscalCoverageStatus.Pending)
            .Select(l => l.SalesInvoiceItem!.SalesInvoice!)
            .Where(i => i.SapDraftEntry == null
                        && i.FiscalKeyVerifiedAt == null
                        && i.ChaveNFe != null
                        && i.ChaveNFe.Length == AccessKeyLength)
            .Select(i => new { i.Key, i.InvoiceDate })
            .Distinct()
            .OrderByDescending(i => i.InvoiceDate)
            .ThenBy(i => i.Key)
            .Select(i => i.Key)
            .ToListAsync(ct);
        if (candidates.Count <= RoundLimit)
            return candidates;

        var rest = candidates.Count - NewestPerRound;
        var take = RoundLimit - NewestPerRound;
        var skip = NewestPerRound + clock.GetUtcNow().Minute * take % rest;
        return candidates.Take(NewestPerRound).Concat(candidates.Skip(skip).Take(take)).ToList();
    }
}
