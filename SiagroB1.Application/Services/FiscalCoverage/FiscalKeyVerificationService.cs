using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.FiscalCoverage;

public enum FiscalKeyVerification { Verified, NotFound, NotAuthorized, NoKey }

/// <summary>
/// Confere no TaxPlus a chave da nota de venda informada à mão (GAC-1226 §5.3): o vínculo dela fica <c>Pending</c> até
/// a chave ser confirmada como autorizada. Grava só <see cref="SalesInvoice.FiscalKeyVerifiedAt"/>; quem ativa o
/// vínculo é o interceptor da cobertura. Só em SAPB1 com a cobertura ligada e com o add-on TaxPlus (<c>taxPlus</c>
/// nulo sem ele). Nunca consulta por período: uma chamada por chave. A gravação é feita com a trava do documento,
/// depois da chamada à API, relendo o documento (chave, existência e situação) para não gravar sobre o que mudou.
/// <para>
/// Conferência real de 21/12/2026: autorizada não basta, a chave precisa ser DESTA nota. Primeiro contra a própria chave
/// (sem chamar o TaxPlus): CNPJ do emitente = o da filial do documento, modelo 55, número e série = os do documento quando
/// ele os tem. Depois contra a resposta do TaxPlus: CNPJ do emitente (<c>cNPJ</c>) e valor da nota (<c>valorDocumento</c>)
/// a no máximo <see cref="SapAmountTolerance"/> do total do documento (a mesma tolerância da nota do
/// SAP). O destinatário não é conferido: a resposta não traz CNPJ/CPF do cliente. Divergência é recusa em pt-BR que diz o
/// que divergiu, sem gravar nada; o vínculo continua pendente.
/// </para>
/// </summary>
public class FiscalKeyVerificationService(
    AppDbContext context,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<FiscalKeyVerificationService> logger,
    NfeNumberReservationService reservation,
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
        var settings = await FiscalCoverageManualGuard.SettingsAsync(context, configuration);
        if (taxPlus is null)
            throw new DefaultException(AddonRequiredMessage);

        var invoice = await context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == invoiceKey, ct)
                      ?? throw new NotFoundException("Documento de saída não encontrado.");
        if (invoice.SapDraftEntry != null)
            throw new DefaultException("A nota deste documento foi emitida pelo Siagro: a situação dela vem do add-on fiscal, não da chave.");

        try
        {
            var (result, mismatch) = await VerifyAsync(taxPlus, invoice, settings.StartDate, ct);
            if (mismatch is not null)
                throw new DefaultException(mismatch);
            return result;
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
        if (taxPlus is null || await FiscalCoverageManualGuard.TrySettingsAsync(context, configuration) is not { } settings)
            return;

        foreach (var key in await RoundKeysAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var invoice = await context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == key, ct);
                if (invoice is not null
                    && (await VerifyAsync(taxPlus, invoice, settings.StartDate, ct)).Mismatch is { } mismatch)
                    // Igual à chave não encontrada: fica pendente e volta na vez dela. A divergência da própria chave nem
                    // pergunta ao TaxPlus; a do valor pergunta de novo (a nota pode ter sido corrigida).
                    logger.LogInformation("Chave do documento de saída {Key} não conferida: {Reason}", key, mismatch);
            }
            catch (DefaultException e) when (e.Message == FiscalCoverageManualGuard.BusyMessage)
            {
                // Documento em outra operação: fica para a próxima rodada.
                logger.LogInformation("Conferência da chave do documento {Key} adiada: documento ocupado.", key);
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

    /// <returns>A situação; com <c>Mismatch</c> preenchido, a chave é de outra nota (nada foi gravado).</returns>
    private async Task<(FiscalKeyVerification Result, string? Mismatch)> VerifyAsync(ITaxPlusApiClient api, SalesInvoice invoice,
        DateTime startDate, CancellationToken ct)
    {
        var accessKey = invoice.ChaveNFe;
        if (accessKey is not { Length: AccessKeyLength } || !accessKey.All(char.IsAsciiDigit))
            return (FiscalKeyVerification.NoKey, null);
        if (invoice.FiscalKeyVerifiedAt != null)
            return (FiscalKeyVerification.Verified, null);

        var branchTaxId = Digits(await context.Branchs.AsNoTracking()
            .Where(b => b.Code == invoice.BranchCode)
            .Select(b => b.TaxId)
            .FirstOrDefaultAsync(ct));
        if (KeyMismatch(accessKey, invoice, invoice.BranchCode, branchTaxId) is { } keyMismatch)
            return (FiscalKeyVerification.NotFound, keyMismatch);

        var document = await api.GetDocumentByKeyAsync(accessKey, ct);
        if (document is null || !string.Equals(document.AccessKey, accessKey, StringComparison.Ordinal))
            return (FiscalKeyVerification.NotFound, null);
        if (document.StatusId != TaxPlusStatus.Authorized)
            return (FiscalKeyVerification.NotAuthorized, null);
        if (await DocumentMismatchAsync(document, invoice, branchTaxId, ct) is { } documentMismatch)
            return (FiscalKeyVerification.NotFound, documentMismatch);

        // A trava vem DEPOIS da API (que demora): ocupada, a ação responde ocupado e a rodada deixa para a próxima.
        await using var documentLock = await FiscalCoverageManualGuard.LockAsync(reservation, invoice.Key);

        // O documento pode ter mudado enquanto a API respondia: só grava sobre o que ainda é o conferido.
        var entry = context.Entry(invoice);
        await entry.ReloadAsync(ct);
        if (entry.State == EntityState.Detached
            || !string.Equals(invoice.ChaveNFe, accessKey, StringComparison.Ordinal)
            || FiscalCoverageRules.StateOf(invoice, startDate).State is not (CoverageDocumentState.Pending or CoverageDocumentState.Active))
            return (FiscalKeyVerification.NotFound, null);

        invoice.FiscalKeyVerifiedAt = clock.GetLocalNow().DateTime;
        await context.SaveChangesAsync(ct);
        return (FiscalKeyVerification.Verified, null);
    }

    private const string OtherNotePrefix = "A chave informada é de outra nota: ";

    /// <summary>
    /// A chave de 44 dígitos carrega cUF(2) AAMM(4) CNPJ(14) modelo(2) série(3) número(9) tpEmis(1) cNF(8) DV(1). Confere o
    /// que o documento tem: emitente da filial, modelo 55, número e série digitados. Emitente com CPF (produtor) vem na chave
    /// como o CPF com três zeros à esquerda. Filial sem CNPJ/CPF no cadastro recusa: sem ele não se sabe se a nota é dela.
    /// </summary>
    internal static string? KeyMismatch(string accessKey, SalesInvoice invoice, string? branchCode, string? branchTaxId)
    {
        var model = accessKey.Substring(20, 2);
        if (model != "55")
            return $"A chave informada não é de NF-e: modelo {model}.";

        if (IssuerId(branchTaxId) is not { } branchIssuer)
            return $"A filial {branchCode} do documento não tem CNPJ/CPF cadastrado: não é possível conferir o emitente da chave.";

        var parts = new List<string>();
        var keyIssuer = accessKey.Substring(6, 14);
        if (keyIssuer != branchIssuer)
            parts.Add(IssuerDivergence(keyIssuer, branchTaxId!));

        var keySeries = int.Parse(accessKey.Substring(22, 3), CultureInfo.InvariantCulture);
        var keyNumber = int.Parse(accessKey.Substring(25, 9), CultureInfo.InvariantCulture);
        var number = Number(invoice.TaxDocumentNumber);
        var series = Number(invoice.TaxDocumentSeries);
        if ((number is { } n && n != keyNumber) || (series is { } s && s != keySeries))
            parts.Add(series is null
                ? $"número {keyNumber}, e o documento é a NF {number}"
                : number is null
                    ? $"série {keySeries}, e o documento é da série {series}"
                    : $"número {keyNumber} série {keySeries}, e o documento é a NF {number} série {series}");

        return parts.Count == 0 ? null : OtherNotePrefix + string.Join("; ", parts) + ".";
    }

    /// <summary>A nota que o TaxPlus devolveu: emitente e valor (quando vêm na resposta) contra a filial e o total do documento.</summary>
    private async Task<string?> DocumentMismatchAsync(TaxPlusDocument document, SalesInvoice invoice, string? branchTaxId,
        CancellationToken ct)
    {
        var parts = new List<string>();
        if (IssuerId(document.IssuerTaxId) is { } issuer && IssuerId(branchTaxId) is { } branchIssuer && issuer != branchIssuer)
            parts.Add(IssuerDivergence(issuer, branchTaxId!));

        if (document.DocumentTotal is { } noteTotal)
        {
            // Total geral do documento (o vNF): soma das linhas, como SalesInvoice.GrandTotal. Tolerância do preço em 6 casas
            // do SAP, a mesma do casamento da linha (SapAmountTolerance), pela soma das quantidades.
            var lines = await context.SalesInvoicesItems.AsNoTracking()
                .Where(i => i.SalesInvoiceKey == invoice.Key)
                .ToListAsync(ct);
            var total = lines.Sum(i => i.GrandTotal);
            if (Math.Abs(noteTotal - total) > SapAmountTolerance.Of(lines.Select(i => i.Quantity)))
                parts.Add($"valor R$ {noteTotal.ToString("N2", PtBr)}, e o documento vale R$ {total.ToString("N2", PtBr)}");
        }

        return parts.Count == 0 ? null : OtherNotePrefix + string.Join("; ", parts) + ".";
    }

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static string? Digits(string? value) =>
        value is null ? null : new string(value.Where(char.IsAsciiDigit).ToArray()) is { Length: > 0 } digits ? digits : null;

    /// <summary>Número ou série digitados ("000123", "1"); nulo quando vazio ou não numérico.</summary>
    private static int? Number(string? value) =>
        Digits(value) is { Length: <= 9 } digits && digits.Length == value!.Trim().Length
            ? int.Parse(digits, CultureInfo.InvariantCulture)
            : null;

    /// <summary>Emitente como a chave o guarda (14 dígitos): CNPJ, ou CPF com três zeros à esquerda; nulo se não for nenhum.</summary>
    private static string? IssuerId(string? digits) => digits switch
    {
        { Length: 14 } => digits,
        { Length: 11 } => "000" + digits,
        _ => null,
    };

    /// <summary>"emitente CNPJ x, e a filial do documento é CNPJ y" (CPF quando a filial tem CPF).</summary>
    private static string IssuerDivergence(string issuer14, string branchDigits) =>
        branchDigits.Length == 11
            ? $"emitente CPF {Cpf(issuer14[3..])}, e a filial do documento é CPF {Cpf(branchDigits)}"
            : $"emitente CNPJ {Cnpj(issuer14)}, e a filial do documento é CNPJ {Cnpj(branchDigits)}";

    private static string Cnpj(string digits) =>
        $"{digits[..2]}.{digits[2..5]}.{digits[5..8]}/{digits[8..12]}-{digits[12..]}";

    private static string Cpf(string digits) => $"{digits[..3]}.{digits[3..6]}.{digits[6..9]}-{digits[9..]}";

    /// <summary>
    /// Até <see cref="RoundLimit"/> documentos com vínculo <c>Pending</c>, sem esboço do Siagro e com chave de 44 dígitos,
    /// os mais recentes primeiro. Sem coluna de tentativa, a nota que o TaxPlus não acha não pode tomar a vaga das outras
    /// para sempre: acima do limite, as <see cref="NewestPerRound"/> mais novas sempre entram e as demais giram pelo número da rodada
    /// (tempo absoluto / intervalo configurado).
    /// </summary>
    private async Task<List<Guid>> RoundKeysAsync(CancellationToken ct)
    {
        var candidates = await context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Status == FiscalCoverageStatus.Pending && l.SalesInvoiceItemKey != null)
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

        // Nº da rodada pelo tempo absoluto e pelo intervalo configurado (não pelo minuto: com 15, 60 ou 1440 minutos o minuto
        // cairia sempre nas mesmas posições). Cada rodada avança uma janela e, no fim da lista, volta ao começo.
        var interval = TimeSpan.FromMinutes(Math.Max(1, await IntervalMinutesAsync(ct)));
        var round = clock.GetUtcNow().UtcTicks / interval.Ticks;
        var rest = candidates.Count - NewestPerRound;
        var take = RoundLimit - NewestPerRound;
        var offset = (int)(round * take % rest);
        return candidates.Take(NewestPerRound)
            .Concat(Enumerable.Range(0, take).Select(i => candidates[NewestPerRound + (offset + i) % rest]))
            .ToList();
    }

    private async Task<int> IntervalMinutesAsync(CancellationToken ct) =>
        await context.SapIntegrationSettings.AsNoTracking()
            .Select(s => s.InvoiceSyncIntervalMinutes)
            .FirstOrDefaultAsync(ct);
}
