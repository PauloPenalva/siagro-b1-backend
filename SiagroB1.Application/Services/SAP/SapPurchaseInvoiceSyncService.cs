using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Acompanha, no Siagro, a nota de entrada que o Confirmar lançou no SAP para o Documento de Entrada de terceiro (GAC-1226
/// fatia 3, spec §6.6). Roda dentro da rodada de <see cref="SapInvoiceSyncService"/> (que já tem a trava da empresa) e no
/// "Atualizar situação" de um documento só (<see cref="RefreshOneAsync"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>A. Confirmado com nota</b> (<c>SapDocEntry</c>): nota viva → tira o aviso desta sincronização e relê o imposto
/// que faltou; nota não achada → aviso; nota cancelada no SAP (<c>OPCH.CANCELED = 'Y'</c>; a linha de estorno <c>'C'</c> tem
/// outro DocEntry e nunca é a nota) → o Estornar de sempre com o passo do SAP pulado (decisão do cliente, 01/12): deu certo →
/// Pendente com o aviso <see cref="CancelledInSapMessage"/>; regra do Siagro recusou → continua Confirmado com
/// <see cref="CancelledButKeptMessage"/> (a data e o motivo), tentado de novo a cada rodada. A Service Layer nunca é chamada
/// neste ramo.</item>
/// <item><b>B. Pendente com ciclo aberto</b> e pedido incerto já assentado: nota VIVA da tentativa anterior → o Confirmar de
/// sempre (usuário <see cref="SapInvoiceSyncService.SyncUser"/>), que adota com todas as conferências das Tasks 7/8; recusa →
/// continua Pendente com <see cref="LiveNoteNotConfirmedMessage"/>. Sem nota viva, nada: o esboço é da limpeza de órfãos.</item>
/// <item><b>C. Contra-nota do produtor com nota no SAP</b> (fatia 4, spec §6.5): sob a trava do documento, tomada uma vez,
/// o <see cref="SapCounterNoteStatusApplier"/> acompanha a NF-e (autorizada → confirma; rejeitada; cancelada). Pendente sem
/// nota e com ciclo aberto (emissão incerta, só com a Service Layer disponível): sob a mesma trava, a nota viva da
/// tentativa anterior é adotada (<see cref="SapCounterNoteIssueService.AdoptPreviousAsync"/>) e a NF-e lida em seguida. Os
/// ramos A e B nunca a veem (as consultas deles filtram Terceiro). A devolução de compra emitida no SAP (fatia 5, spec
/// §6.5) segue o mesmo ramo, com a nota em ORPC (lida em lote na tabela dela) e a adoção por
/// <see cref="SapPurchaseReturnIssueService.AdoptPreviousAsync"/>.</item>
/// </list>
/// Documento sem <c>SapDocEntry</c> e sem ciclo aberto (inclusive o confirmado antes de a filial ser ligada) nunca é lido.
/// <para>
/// <b>A trava <c>nfe:{Key}</c> é de sessão e NÃO é reentrante.</b> Quando a sincronização delega ao Estornar ou ao Confirmar,
/// são eles que a tomam (a sincronização não a segura em volta da chamada, senão o documento nunca andaria). Quando ela mesma
/// grava (aviso, imposto relido), toma-a pela porta do escopo (<see cref="IPurchaseInvoiceErpDocument.LockAsync"/>) e relê o
/// documento. Trava ocupada (Confirmar/Estornar em andamento) → o documento fica para a próxima rodada, sem aviso.
/// </para>
/// <para>
/// Cada documento roda no próprio escopo de DI, com a empresa repetida (escopo novo não a herda): um Estornar que falha no
/// meio deixa o contexto sujo. Falha num documento só vai para o log.
/// </para>
/// </remarks>
public class SapPurchaseInvoiceSyncService(AppDbContext context, SapPurchaseInvoiceReader reader,
    IServiceScopeFactory scopes, ICompanyContext companyContext, ISapInvoiceSyncLock syncLock, TimeProvider clock,
    ILogger<SapPurchaseInvoiceSyncService> logger, SapDocumentRequestLog? requests = null,
    ISapServiceLayerClient? serviceLayer = null, SapServiceLayerOptions? serviceLayerOptions = null)
{
    /// <summary>A nota foi cancelada no SAP e o documento voltou a Pendente. {0} = <c>OPCH.UpdateDate</c> (ou o dia da detecção).</summary>
    public const string CancelledInSapMessage =
        "A nota de entrada foi cancelada no SAP em {0:dd/MM/yyyy}: confira e confirme de novo, ou cancele o documento.";

    /// <summary>A nota foi cancelada no SAP, mas uma regra do Siagro recusou o estorno. {0} = data, {1} = o motivo.</summary>
    public const string CancelledButKeptMessage =
        "A nota de entrada foi cancelada no SAP em {0:dd/MM/yyyy}, mas o documento continua Confirmado: {1}";

    /// <summary>A nota do documento não está em OPCH. {0} = número da nota no SAP.</summary>
    public const string NoteNotFoundMessage = "A nota de entrada {0} não foi localizada no SAP: confira no SAP.";

    /// <summary>A nota de crédito (ORPC) da devolução não foi achada no SAP. {0} = número da nota no SAP.</summary>
    public const string ReturnNotFoundMessage = "A devolução {0} não foi localizada no SAP: confira no SAP.";

    /// <summary>Pendente com nota viva de uma tentativa anterior e a confirmação recusada. {0} = número da nota, {1} = o motivo.</summary>
    public const string LiveNoteNotConfirmedMessage =
        "Há uma nota de entrada lançada no SAP para este documento (nota {0}), mas a confirmação não foi concluída: {1} Confirme o documento ou cancele a nota no SAP.";

    /// <summary>Pendente com nota viva de uma tentativa anterior e a filial desligada depois. {0} = número da nota.</summary>
    public const string BranchOffWithLiveNoteMessage =
        "Este documento tem a nota de entrada {0} lançada no SAP e a filial não lança mais pelo Siagro: cancele a nota no SAP ou religue o lançamento.";

    /// <summary>
    /// Contra-nota de emissão incerta cuja nota viva no SAP a rodada não pôde adotar. {0} = número da nota no SAP,
    /// {1} = a recusa (não confere, já de outro documento, mês fechado).
    /// </summary>
    public const string CounterNoteNotAdoptedMessage =
        "Há uma contra-nota de uma tentativa anterior no SAP (nota de entrada {0}) que não foi adotada: {1}";

    /// <summary>A mesma recusa para a devolução de compra (fatia 5). {0} = número da nota de crédito no SAP, {1} = a recusa.</summary>
    public const string PurchaseReturnNotAdoptedMessage =
        "Há uma devolução de uma tentativa anterior no SAP (nota de crédito {0}) que não foi adotada: {1}";

    public const string NotPostedBySiagroMessage =
        "Este documento não foi lançado pelo Siagro no SAP: não há situação a atualizar.";

    /// <summary>Erro informativo do pedido <c>CancelInvoice</c> que a sincronização grava para fechar o ciclo.</summary>
    internal const string CancelledOutsideNote = "Nota de entrada cancelada no SAP fora do Siagro; acompanhada pela sincronização.";

    private const SapRequestDocumentType RequestType = SapRequestDocumentType.PurchaseInvoice;

    /// <summary>Empresa da execução corrente, repetida em cada escopo filho.</summary>
    private CompanyInfo _company = null!;

    /// <summary>Confirmado com nota no SAP, como a rodada o lê.</summary>
    /// <param name="MissingTax">Alguma linha sem o código de imposto do SAP (a leitura de volta falhou na confirmação). Nunca
    /// no documento adotado do fiscal (<c>SapAdopted</c>): a nota digitada no SAP pode não ter o código, e a adoção que não
    /// leu o imposto sempre deixa aviso — sem aviso, o nulo é o valor da nota. O aviso que sai relê o que está nulo.</param>
    /// <param name="CardCode">Fornecedor do documento: a linha de OPCH só é a nota dele com o mesmo fornecedor (K4).</param>
    internal sealed record ConfirmedRow(Guid Key, int DocEntry, int? SapDocNum, string? SapPendingReason, bool MissingTax,
        string? CardCode = null, DateTime? SapPendingAt = null);

    /// <summary>
    /// Confirmados do tipo acompanhado com nota no SAP (<paramref name="key"/> = só um); estática para o teste de tradução.
    /// O confirmado antes de a filial ser ligada não tem <c>SapDocEntry</c> e nunca entra.
    /// </summary>
    internal static IQueryable<ConfirmedRow> ConfirmedCandidatesQuery(AppDbContext db, Guid? key = null) =>
        db.PurchaseInvoices.AsNoTracking()
            .Where(p => p.InvoiceStatus == InvoiceStatus.Confirmed && p.SapDocEntry != null
                        && p.IssuerType == DocumentIssuerType.ThirdParty && p.InvoiceType == PurchaseInvoiceType.Normal
                        && p.TaxDocumentKind == TaxDocumentKind.Nfe
                        && (key == null || p.Key == key))
            .OrderBy(p => p.SapDocEntry)
            .Select(p => new ConfirmedRow(p.Key, p.SapDocEntry!.Value, p.SapDocNum, p.SapPendingReason,
                !p.SapAdopted && db.PurchaseInvoicesItems.Any(l => l.PurchaseInvoiceKey == p.Key && l.SapTaxCode == null),
                p.CardCode,
                p.SapPendingAt));

    /// <summary>
    /// Pendentes do tipo acompanhado, sem nota, com um pedido de criação/efetivação de nota de entrada incerto (Pending,
    /// Unknown) ou que registrou uma nota (Succeeded com <c>SapDocEntry</c>: a limpeza de órfãos grava assim a nota achada),
    /// mais velho que <paramref name="cutoff"/> e de um ciclo ainda aberto (sem <c>DeleteDraft</c>/<c>CancelInvoice</c>
    /// Succeeded da mesma referência, a regra de <see cref="SapDocumentRequestLog.LastOpenCreateAsync"/>). Estática para o
    /// teste de tradução.
    /// </summary>
    internal static IQueryable<Guid> PendingCandidatesQuery(AppDbContext db, DateTime cutoff) =>
        PendingCycleQuery(db, cutoff,
            p => p.IssuerType == DocumentIssuerType.ThirdParty && p.InvoiceType == PurchaseInvoiceType.Normal);

    /// <summary>
    /// A mesma regra de <see cref="PendingCandidatesQuery"/> para a contra-nota do produtor (fatia 4, P6): Próprio com
    /// <c>ProducerInvoiceKey</c>, Pendente, sem nota no SAP e com ciclo aberto já assentado — a emissão que ficou incerta.
    /// Também a devolução de compra emitida no SAP (fatia 5), com o ciclo de tipo <see cref="SapRequestDocumentType.PurchaseReturn"/>.
    /// Estática para o teste de tradução.
    /// </summary>
    internal static IQueryable<Guid> CounterNotePendingCycleQuery(AppDbContext db, DateTime cutoff) =>
        PendingCycleQuery(db, cutoff, p => p.IssuerType == DocumentIssuerType.Own
                                           && ((p.InvoiceType == PurchaseInvoiceType.Normal && p.ProducerInvoiceKey != null)
                                               || (p.InvoiceType == PurchaseInvoiceType.Return && p.IsNfeReturn)));

    private static IQueryable<Guid> PendingCycleQuery(AppDbContext db, DateTime cutoff,
        Expression<Func<PurchaseInvoice, bool>> kind) =>
        db.PurchaseInvoices.AsNoTracking()
            .Where(kind)
            .Where(p => p.InvoiceStatus == InvoiceStatus.Pending && p.SapDocEntry == null
                        && p.TaxDocumentKind == TaxDocumentKind.Nfe
                        // O ciclo da devolução é registrado com o tipo dela; o dos demais, como nota de entrada.
                        && db.SapDocumentRequests.Any(r => r.DocumentType == (p.InvoiceType == PurchaseInvoiceType.Return
                                ? SapRequestDocumentType.PurchaseReturn : RequestType)
                            && r.DocumentKey == p.Key
                            && (r.Operation == SapRequestOperation.CreateDraft || r.Operation == SapRequestOperation.ConvertDraft)
                            && r.Status != SapRequestStatus.Failed
                            && (r.Status != SapRequestStatus.Succeeded || r.SapDocEntry != null)
                            && (r.UpdatedAt ?? r.CreatedAt) <= cutoff
                            && !db.SapDocumentRequests.Any(c => c.DocumentType == r.DocumentType && c.DocumentKey == p.Key
                                && c.Reference == r.Reference && c.Status == SapRequestStatus.Succeeded
                                && (c.Operation == SapRequestOperation.DeleteDraft
                                    || c.Operation == SapRequestOperation.CancelInvoice))))
            .OrderBy(p => p.Key)
            .Select(p => p.Key);

    /// <summary>Contra-nota (ou devolução) com nota no SAP, como o ramo C a lê antes de decidir se pede a trava.</summary>
    /// <param name="Kind">Tabela da nota no SAP: OPCH (contra-nota) ou ORPC (devolução).</param>
    internal sealed record CounterNoteRow(Guid Key, int DocEntry, InvoiceStatus Status, NfeStatus NfeStatus,
        bool HasConfirmationError, DateTime? NfeAuthorizedAt, string? CardCode, string? SapPendingReason,
        SapMarketingDocument Kind);

    /// <summary>
    /// Contra-notas do produtor (GAC-1226 fatia 4, <see cref="PurchaseInvoiceSapTracking.IsCounterNoteKind"/>) com nota no
    /// SAP, Pendentes ou Confirmadas, com a NF-e em processamento, rejeitada, denegada (a OPCH cancelada pelo Fiscal a
    /// devolve a Pendente) ou autorizada (acompanhada até ser cancelada). Também a devolução de compra emitida no SAP
    /// (fatia 5, <see cref="PurchaseInvoiceSapTracking.IsPurchaseReturnKind"/>), com a nota em ORPC. Estática para o teste de
    /// tradução.
    /// </summary>
    internal static IQueryable<CounterNoteRow> CounterNoteCandidatesQuery(AppDbContext db) =>
        db.PurchaseInvoices.AsNoTracking()
            .Where(p => p.IssuerType == DocumentIssuerType.Own && p.TaxDocumentKind == TaxDocumentKind.Nfe
                        && ((p.InvoiceType == PurchaseInvoiceType.Normal && p.ProducerInvoiceKey != null)
                            || (p.InvoiceType == PurchaseInvoiceType.Return && p.IsNfeReturn))
                        && p.SapDocEntry != null
                        && (p.InvoiceStatus == InvoiceStatus.Pending || p.InvoiceStatus == InvoiceStatus.Confirmed)
                        && (p.NfeStatus == NfeStatus.Processing || p.NfeStatus == NfeStatus.Rejected
                            || p.NfeStatus == NfeStatus.Denied || p.NfeStatus == NfeStatus.Authorized))
            .OrderBy(p => p.SapDocEntry)
            .Select(p => new CounterNoteRow(p.Key, p.SapDocEntry!.Value, p.InvoiceStatus, p.NfeStatus,
                p.NfeConfirmationError != null && p.NfeConfirmationError != "", p.NfeAuthorizedAt, p.CardCode,
                p.SapPendingReason,
                p.InvoiceType == PurchaseInvoiceType.Return
                    ? SapMarketingDocument.PurchaseCreditNote
                    : SapMarketingDocument.PurchaseInvoice));

    /// <summary>
    /// A contra-nota precisa da trava e do <see cref="SapCounterNoteStatusApplier"/> nesta rodada? Lida a OPCH em lote antes:
    /// sim para OPCH ausente/de outro fornecedor/cancelada, aviso de nota não achada a tirar, NF-e em processamento ou
    /// rejeitada, autorizada e Pendente sem erro de confirmação (P2) e autorizada dentro da janela do add-on
    /// (<see cref="SapInvoiceSyncService.PerDocumentAuthorizedWindowDays"/>). A Confirmada autorizada antiga com a nota viva,
    /// e a denegada com a nota viva, ficam sem trava e sem leitura por documento.
    /// </summary>
    internal static bool CounterNoteNeedsAction(CounterNoteRow row, SapPurchaseInvoiceRef? note, DateTime now)
    {
        if (!IsNoteOf(row.CardCode, note) || note!.Canceled == "Y" || IsNoteNotFoundWarning(row.SapPendingReason))
            return true;

        return row.NfeStatus switch
        {
            NfeStatus.Processing or NfeStatus.Rejected => true,
            NfeStatus.Authorized => (row.Status == InvoiceStatus.Pending && !row.HasConfirmationError)
                                    || row.NfeAuthorizedAt is null
                                    || row.NfeAuthorizedAt >= now.AddDays(-SapInvoiceSyncService.PerDocumentAuthorizedWindowDays),
            _ => false,
        };
    }

    /// <summary>Chamado pela rodada, que já tem a trava da empresa.</summary>
    /// <param name="serviceLayerDown">A rodada já achou a Service Layer fora nesta execução (BE-M3): o ramo B, que adota
    /// pela Service Layer (sonda do Confirmar), fica para a próxima rodada. O ramo A não usa a Service Layer.</param>
    public virtual async Task SyncAllAsync(CancellationToken ct, bool serviceLayerDown = false)
    {
        _company = companyContext.Current
                   ?? throw new InvalidOperationException(
                       "Sincronização dos documentos de entrada sem empresa definida: não pode rodar no banco padrão.");

        await SyncConfirmedAsync(ct);
        // C (fatia 4): a contra-nota com nota no SAP — não usa a Service Layer.
        await SyncCounterNotesAsync(ct);
        if (serviceLayerDown)
        {
            logger.LogDebug("Service Layer fora nesta rodada: documentos de entrada com tentativa anterior ficam para a próxima.");
            return;
        }

        // C (fatia 4, Task 11b): a contra-nota de emissão incerta — a sonda da tentativa anterior usa a Service Layer.
        await SyncCounterNotePendingAsync(ct);
        await SyncPendingAsync(ct);
    }

    // ---------- A: Confirmado com nota no SAP ----------

    private async Task SyncConfirmedAsync(CancellationToken ct)
    {
        var rows = await ConfirmedCandidatesQuery(context).ToListAsync(ct);
        if (rows.Count == 0)
            return;

        Dictionary<int, SapPurchaseInvoiceRef> notes;
        try
        {
            notes = (await reader.FindByDocEntriesAsync(rows.Select(r => r.DocEntry).ToList(), ct))
                .ToDictionary(n => n.DocEntry);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            // Nota não lida não é nota sumida: nada é marcado, a próxima rodada tenta de novo.
            logger.LogWarning(e, "Notas de entrada do SAP não lidas: {Count} documento(s) de entrada ficam para a próxima rodada.",
                rows.Count);
            return;
        }

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await SyncConfirmedOneAsync(row, notes.GetValueOrDefault(row.DocEntry), interactive: false, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Um documento com problema não pode parar os demais.
                logger.LogError(e, "Falha ao sincronizar o documento de entrada {Key} (nota de entrada SAP {DocEntry}).",
                    row.Key, row.DocEntry);
            }
        }
    }

    /// <param name="interactive">"Atualizar situação": trava do documento ocupada vira a recusa <see cref="SapPurchaseInvoicePostService.BusyMessage"/>.</param>
    private async Task SyncConfirmedOneAsync(ConfirmedRow row, SapPurchaseInvoiceRef? note, bool interactive,
        CancellationToken ct)
    {
        if (!IsNoteOf(row, note))
        {
            // Nota ausente, de outro fornecedor ou a linha de estorno ('C') de outra nota: NÃO é a nota do documento e NÃO é
            // cancelamento (base errada, DocEntry trocado). Só avisa; nada é estornado nem limpo.
            var text = Cut(string.Format(NoteNotFoundMessage, row.SapDocNum ?? row.DocEntry));
            if (row.SapPendingReason == text)
            {
                logger.LogDebug("Documento de entrada {Key}: aviso mantido — {Reason}", row.Key, text);
                return;
            }

            logger.LogWarning("Nota de entrada {DocEntry} do documento {Key} não foi encontrada no SAP (achada: {Found}).",
                row.DocEntry, row.Key, note is null ? "nada" : $"fornecedor {note.CardCode}, CANCELED = '{note.Canceled}'");
            await WarnAsync(row.Key, i => i.InvoiceStatus == InvoiceStatus.Confirmed && i.SapDocEntry == row.DocEntry,
                _ => text, interactive, ct);
            return;
        }

        if (note!.Canceled == "Y")
        {
            await FollowCancellationAsync(row, note, interactive, ct);
            return;
        }

        // Nota viva sem nada a corrigir: nem a trava é pedida. O aviso do imposto (BE-C1: campo que não coube) e o de duas
        // notas vivas (BE-I3a) também pedem a releitura — senão ficariam para sempre.
        if (!IsOwnConfirmedWarning(row.SapPendingReason) && !row.MissingTax && !IsTaxWarning(row.SapPendingReason)
            && !IsTwoLiveNotesWarning(row.SapPendingReason))
            return;

        await UnderDocumentLockAsync(row.Key, interactive, async db =>
        {
            var invoice = await db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Key == row.Key, ct);
            if (invoice is not { InvoiceStatus: InvoiceStatus.Confirmed } || invoice.SapDocEntry != row.DocEntry)
                return;

            if (IsOwnConfirmedWarning(invoice.SapPendingReason))
                PurchaseInvoiceSapTracking.ClearPending(invoice);

            // RR5: saído o aviso de duas notas, o imposto é relido sempre (ele pode ter escondido o aviso do imposto).
            var twoNotesLeft = IsTwoLiveNotesWarning(invoice.SapPendingReason) && await RecheckOtherLiveNotesAsync(invoice, ct);

            var lines = await db.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == invoice.Key).ToListAsync(ct);
            if (twoNotesLeft || lines.Any(l => l.SapTaxCode is null) || IsTaxWarning(invoice.SapPendingReason))
                await RereadTaxesAsync(invoice, lines, ct);

            await RestoreMotherWarningAsync(db, invoice, ct);
            await db.SaveChangesAsync(ct);
        });
    }

    /// <summary>
    /// GAC-1226 parte B: o aviso que saiu podia cobrir o da remessa sem NF mãe ou com a mãe cancelada. Com a cobertura de compra
    /// desligada não há entrega futura. Este serviço só existe em SAPB1.
    /// </summary>
    private async Task RestoreMotherWarningAsync(AppDbContext db, PurchaseInvoice invoice, CancellationToken ct)
    {
        if (invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance
            && await PurchaseCoverageSettings.TryReadAsync(db, isSapB1: true, ct) is not null)
            await PurchaseFutureDeliveryRules.RestoreMotherWarningAsync(db, invoice, clock.GetLocalNow().DateTime, ct);
    }

    /// <summary>
    /// BE-I3(a): o aviso de duas notas vivas (<see cref="SapPurchaseInvoicePostService.TwoLiveNotesMessage"/>) sai quando,
    /// relidas as notas vivas do mesmo fornecedor/número/série, só resta a do documento (devolve true: quem chama relê o
    /// imposto); mudou a lista das outras → o aviso é reescrito (RR5). Leitura que falha: o aviso fica.
    /// </summary>
    private async Task<bool> RecheckOtherLiveNotesAsync(PurchaseInvoice invoice, CancellationToken ct)
    {
        if (!int.TryParse(invoice.TaxDocumentNumber?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || string.IsNullOrWhiteSpace(invoice.CardCode) || string.IsNullOrWhiteSpace(invoice.TaxDocumentSeries))
            return false;

        IReadOnlyList<SapPurchaseInvoiceRef> live;
        try
        {
            live = await reader.FindLiveBySupplierNoteAsync(invoice.CardCode, number, invoice.TaxDocumentSeries.Trim(), ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Notas vivas da nota do documento de entrada {Key} não relidas.", invoice.Key);
            return false;
        }

        var others = live.Where(n => n.DocEntry != invoice.SapDocEntry).ToList();
        if (others.Count == 0)
        {
            logger.LogInformation("Documento de entrada {Key}: só resta a nota {DocEntry} viva no SAP; aviso de duas notas retirado.",
                invoice.Key, invoice.SapDocEntry);
            PurchaseInvoiceSapTracking.ClearPending(invoice);
            return true;
        }

        var text = Cut(SapPurchaseInvoicePostService.TwoLiveNotesText(invoice, invoice.SapDocNum, others));
        if (text != invoice.SapPendingReason)
        {
            logger.LogWarning("Documento de entrada {Key}: notas vivas mudaram — {Reason}", invoice.Key, text);
            PurchaseInvoiceSapTracking.ClearPending(invoice);
            PurchaseInvoiceSapTracking.SetPending(invoice, text, clock.GetLocalNow().DateTime);
        }

        return false;
    }

    /// <summary>
    /// O imposto que a leitura de volta da confirmação não gravou (Task 6, <see cref="SapPurchaseInvoicePostService.TaxReadFailedMessage"/>):
    /// lido de novo pela mesma regra (linha pela posição, conferindo o item; tudo ou nada). Deu certo → o aviso do imposto sai.
    /// </summary>
    private async Task RereadTaxesAsync(PurchaseInvoice invoice, List<PurchaseInvoiceItem> lines, CancellationToken ct)
    {
        IReadOnlyList<SapPurchaseLineTaxes> taxes;
        try
        {
            // Sem as linhas do SAP que o documento adotado não tem; na nota lançada pelo Siagro, todas têm.
            taxes = SapPurchaseInvoiceReadBack.DocumentLines(
                await reader.ReadLineTaxesAsync(invoice.SapDocEntry!.Value, ct));
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Imposto da nota de entrada {DocEntry} do documento {Key} não relido.", invoice.SapDocEntry,
                invoice.Key);
            // O adotado só é relido por um aviso (ConfirmedRow.MissingTax): se o que o trouxe aqui acabou de sair, o do imposto
            // fica no lugar até a leitura dar certo.
            if (invoice is { SapAdopted: true, SapPendingReason: null })
                PurchaseInvoiceSapTracking.SetPending(invoice, SapPurchaseInvoicePostService.TaxReadFailedMessage,
                    clock.GetLocalNow().DateTime);
            return;
        }

        if (!SapPurchaseInvoicePostService.TryApplyTaxes(SapPurchaseInvoiceDraftBuilder.Ordered(lines), taxes))
        {
            // O aviso do imposto continua no documento; o log não repete o problema a cada rodada (BE-M6: Debug). Sem aviso
            // nenhum (o de duas notas acabou de sair e o escondia — RR5), o do imposto volta.
            logger.LogDebug("Imposto da nota de entrada {DocEntry} ainda não casa com as linhas do documento {Key}.",
                invoice.SapDocEntry, invoice.Key);
            if (invoice.SapPendingReason is null)
                PurchaseInvoiceSapTracking.SetPending(invoice, SapPurchaseInvoicePostService.TaxReadFailedMessage,
                    clock.GetLocalNow().DateTime);
            return;
        }

        if (IsTaxWarning(invoice.SapPendingReason))
            PurchaseInvoiceSapTracking.ClearPending(invoice);
    }

    /// <summary>
    /// Nota cancelada no SAP com o documento Confirmado: o Estornar de sempre, com o passo do SAP pulado
    /// (<c>sapAlreadyCancelled</c>). Ele toma a trava do documento (não reentrante): a sincronização não a segura aqui.
    /// </summary>
    private async Task FollowCancellationAsync(ConfirmedRow row, SapPurchaseInvoiceRef note, bool interactive,
        CancellationToken ct)
    {
        // K2: o ciclo é lido ANTES do estorno — um Confirmar novo logo depois dele abriria outro ciclo, que não é desta nota.
        var cycleReference = await OpenCycleReferenceAsync(row.Key);
        var reversed = false;
        try
        {
            // BE-I1: só se o documento ainda aponta a nota vista cancelada (conferido sob a trava, pelo Estornar).
            await RunInCompanyScopeAsync(async sp => reversed = await sp
                .GetRequiredService<PurchaseInvoicesReverseConfirmService>()
                .ExecuteAsync(row.Key, SapInvoiceSyncService.SyncUser, sapAlreadyCancelled: true,
                    expectedSapDocEntry: row.DocEntry));
        }
        catch (DefaultException e) when (SapPurchaseInvoicePostService.IsBusy(e))
        {
            // Confirmar/Estornar em andamento: normal, fica para a próxima rodada.
            if (interactive)
                throw;
            logger.LogInformation("Documento de entrada {Key} em uso por outra operação; fica para a próxima rodada.", row.Key);
            return;
        }
        catch (NotFoundException)
        {
            return; // excluído no meio da rodada
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            // Regra do Siagro recusou (mês fechado, título baixado...): continua Confirmado, com a data e o motivo; tentado de
            // novo a cada rodada até resolver. O mesmo texto não regrava nem pede a trava; o alerta no log só quando muda.
            var kept = Cut(string.Format(CultureInfo.InvariantCulture, CancelledButKeptMessage,
                CancellationDate(note, row.SapPendingReason, row.SapPendingAt), e.Message));
            if (row.SapPendingReason == kept)
            {
                logger.LogDebug("Documento de entrada {Key}: aviso mantido — {Reason}", row.Key, kept);
                return;
            }

            logger.LogWarning("Nota de entrada {DocEntry} cancelada no SAP; o documento {Key} continua Confirmado: {Reason}",
                row.DocEntry, row.Key, e.Message);
            await WarnAsync(row.Key, i => i.InvoiceStatus == InvoiceStatus.Confirmed && i.SapDocEntry == row.DocEntry,
                invoice => string.Format(CultureInfo.InvariantCulture, CancelledButKeptMessage,
                    CancellationDate(note, invoice.SapPendingReason, invoice.SapPendingAt), e.Message), interactive, ct);
            return;
        }

        if (!reversed)
        {
            // O documento já não aponta a nota cancelada (estornado e confirmado de novo nesse meio tempo): nada a fazer,
            // e o ciclo, que agora pode ser de outra nota, não é fechado.
            logger.LogInformation("Documento de entrada {Key} já não aponta a nota {DocEntry} cancelada no SAP; nada feito.",
                row.Key, row.DocEntry);
            return;
        }

        logger.LogWarning("Nota de entrada {DocEntry} cancelada no SAP: documento de entrada {Key} de volta a Pendente.",
            row.DocEntry, row.Key);
        await CloseCycleAsync(row.Key, row.DocEntry, cycleReference);
        await WarnAsync(row.Key, i => i.InvoiceStatus == InvoiceStatus.Pending && i.SapDocEntry == null,
            invoice => string.Format(CultureInfo.InvariantCulture, CancelledInSapMessage,
                CancellationDate(note, invoice.SapPendingReason, invoice.SapPendingAt)),
            interactive, ct);
    }

    /// <summary>A linha de OPCH é a nota do documento: existe, não é linha de estorno e é do mesmo fornecedor (K4).</summary>
    private static bool IsNoteOf(ConfirmedRow row, SapPurchaseInvoiceRef? note) => IsNoteOf(row.CardCode, note);

    /// <summary>A mesma regra pelo fornecedor do documento (também a contra-nota, <see cref="SapCounterNoteStatusApplier"/>).</summary>
    internal static bool IsNoteOf(string? cardCode, SapPurchaseInvoiceRef? note) =>
        note is { Canceled: null or "N" or "Y" }
        && string.Equals(note.CardCode?.Trim(), cardCode?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>O aviso <see cref="NoteNotFoundMessage"/> ou <see cref="ReturnNotFoundMessage"/> (qualquer número): sai quando a nota volta a ser achada.</summary>
    internal static bool IsNoteNotFoundWarning(string? reason) =>
        MatchesTemplate(reason, NoteNotFoundMessage) || MatchesTemplate(reason, ReturnNotFoundMessage);

    private Task<string?> OpenCycleReferenceAsync(Guid key) => OpenCycleReferenceAsync(requests, key, logger);

    /// <summary>
    /// Referência do ciclo aberto do documento (nulo: nenhum, ou o registro não pôde ser lido — só log). Também a contra-nota
    /// cancelada no SAP (<see cref="SapCounterNoteStatusApplier"/>).
    /// </summary>
    internal static async Task<string?> OpenCycleReferenceAsync(SapDocumentRequestLog? requests, Guid key, ILogger logger,
        SapRequestDocumentType documentType = RequestType)
    {
        if (requests is null)
            return null;

        try
        {
            return (await requests.LastOpenCreateAsync(key, documentType))?.Reference;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Ciclo do lançamento do documento de entrada {Key} não lido no registro de pedidos.", key);
            return null;
        }
    }

    /// <summary>
    /// <c>OPCH.UpdateDate</c> da nota; nula → o dia em que o aviso de cancelamento já gravado foi detectado ou, sem ele, hoje
    /// (o texto não muda a cada dia).
    /// </summary>
    private DateTime CancellationDate(SapPurchaseInvoiceRef note, string? currentReason, DateTime? currentSince) =>
        note.UpdateDate?.Date
        ?? (IsCancelledWarning(currentReason) ? currentSince?.Date : null)
        ?? clock.GetLocalNow().Date;

    /// <summary>
    /// Fecha o ciclo do lançamento para a sonda do Confirmar (<see cref="SapDocumentRequestLog.LastOpenCreateAsync"/>): pedido
    /// <c>CancelInvoice</c> Succeeded com a referência do ciclo LIDA ANTES do estorno (<paramref name="reference"/>), como o
    /// Estornar pelo Siagro grava. Sem ele, o próximo Confirmar sondaria a nota cancelada (nunca a adota, mas pode esperar o
    /// tempo mínimo). Sem ciclo aberto (o Estornar já o fechou e a gravação do Siagro falhou), nada. Falha só vai para o log:
    /// o documento já está Pendente. Também a contra-nota cancelada no SAP (<see cref="SapCounterNoteStatusApplier"/>).
    /// </summary>
    private Task CloseCycleAsync(Guid key, int docEntry, string? reference) =>
        CloseCycleAsync(requests, key, docEntry, reference, logger);

    /// <inheritdoc cref="CloseCycleAsync(Guid, int, string?)"/>
    internal static async Task CloseCycleAsync(SapDocumentRequestLog? requests, Guid key, int docEntry, string? reference,
        ILogger logger, SapRequestDocumentType documentType = RequestType)
    {
        if (requests is null || reference is null)
            return;

        try
        {
            var requestKey = await requests.OpenAsync(key, SapRequestOperation.CancelInvoice, reference,
                SapInvoiceSyncService.SyncUser, documentType);
            await requests.CloseAsync(requestKey, SapRequestStatus.Succeeded, docEntry: docEntry, error: CancelledOutsideNote);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Ciclo do lançamento do documento de entrada {Key} não fechado no registro de pedidos.", key);
        }
    }

    // ---------- C: contra-nota do produtor com nota no SAP (fatia 4) ----------

    private async Task SyncCounterNotesAsync(CancellationToken ct)
    {
        var rows = await CounterNoteCandidatesQuery(context).ToListAsync(ct);
        if (rows.Count == 0)
            return;

        // OPCH/ORPC em lote, uma leitura por tabela (o leitor divide em blocos), ANTES de qualquer trava: só quem tem o que
        // fazer pede a trava e é relido. A chave leva a tabela: o mesmo DocEntry em OPCH e ORPC são notas diferentes.
        var notes = new Dictionary<(SapMarketingDocument, int), SapPurchaseInvoiceRef>();
        try
        {
            foreach (var group in rows.GroupBy(r => r.Kind))
                foreach (var found in await FindByDocEntriesAsync(group.Key, group.Select(r => r.DocEntry).ToList(), ct))
                    notes[(group.Key, found.DocEntry)] = found;
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Notas do SAP não lidas: {Count} contra-nota(s) ou devolução(ões) ficam para a próxima rodada.",
                rows.Count);
            return;
        }

        var now = clock.GetLocalNow().DateTime;
        var keys = rows.Where(r => CounterNoteNeedsAction(r, notes.GetValueOrDefault((r.Kind, r.DocEntry)), now))
            .Select(r => r.Key).ToList();
        for (var i = 0; i < keys.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // O applier relê a OPCH sob a trava: a leitura em lote só decide quem entra.
                await ApplyCounterNoteAsync(keys[i], interactive: false, ct);
            }
            catch (Exception e) when (IsSapUnavailable(e))
            {
                logger.LogWarning(e, "SAP indisponível: {Count} contra-nota(s) ou devolução(ões) ficam para a próxima rodada.", keys.Count - i);
                break;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Falha ao sincronizar o documento próprio (contra-nota ou devolução) {Key}.", keys[i]);
            }
        }
    }

    /// <summary>
    /// Leitura em lote na tabela do tipo. A nota de entrada segue pela sobrecarga sem tipo (o caminho da fatia 4, que os
    /// leitores de teste e de produção sobrescrevem); a nota de crédito, pela sobrecarga com o tipo (ORPC).
    /// </summary>
    private Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(SapMarketingDocument kind,
        IReadOnlyCollection<int> docEntries, CancellationToken ct) =>
        kind == SapMarketingDocument.PurchaseInvoice
            ? reader.FindByDocEntriesAsync(docEntries, ct)
            : reader.FindByDocEntriesAsync(kind, docEntries, ct);

    /// <summary>
    /// Uma contra-nota: escopo próprio, a trava <c>nfe:{Key}</c> uma vez pela porta do escopo e, sob ela, o
    /// <see cref="SapCounterNoteStatusApplier"/> (que confirma sem tomar a trava de novo). Trava ocupada → próxima rodada
    /// (no "Atualizar situação", a recusa <see cref="SapPurchaseInvoicePostService.BusyMessage"/>).
    /// </summary>
    private Task ApplyCounterNoteAsync(Guid key, bool interactive, CancellationToken ct) =>
        UnderDocumentLockInScopeAsync(key, interactive, async sp =>
        {
            var note = await sp.GetRequiredService<AppDbContext>().PurchaseInvoices.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Key == key, ct);
            if (note is null)
                return; // excluída no meio da rodada
            await sp.GetRequiredService<SapCounterNoteStatusApplier>().ApplyAsync(note, heldLock: true);
        });

    /// <summary>
    /// Contra-notas Pendentes sem nota no SAP com ciclo aberto já assentado (a emissão ficou incerta): a nota viva da
    /// tentativa anterior que confere é adotada e a NF-e lida na mesma passada. Nunca cria nada no SAP. Gravação bloqueada
    /// pela guarda de ambiente → nada nesta rodada (a adoção grava pedidos do ciclo).
    /// </summary>
    private async Task SyncCounterNotePendingAsync(CancellationToken ct)
    {
        if (requests is null)
            return;
        if (serviceLayerOptions?.WriteBlockReason is { } blocked)
        {
            logger.LogDebug("Contra-notas e devoluções de emissão incerta ficam para depois: {Reason}", blocked);
            return;
        }

        var cutoff = clock.GetLocalNow().DateTime - SapSalesInvoiceDraftService.ConversionSettleTime;
        var keys = await CounterNotePendingCycleQuery(context, cutoff).ToListAsync(ct);
        for (var i = 0; i < keys.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await AdoptCounterNoteAsync(keys[i], interactive: false, ct);
            }
            catch (Exception e) when (IsSapUnavailable(e))
            {
                logger.LogWarning(e, "SAP indisponível: {Count} contra-nota(s) ou devolução(ões) de emissão incerta ficam para a próxima rodada.",
                    keys.Count - i);
                break;
            }
            catch (Exception e) when (e is DefaultException or BusinessException)
            {
                // A recusa de negócio da adoção já virou aviso no documento (AdoptCounterNoteAsync). Aqui o resto: leitura do
                // SAP que falhou, nota do produtor fora do lugar. Fica para a próxima rodada.
                logger.LogWarning("Documento próprio (contra-nota ou devolução) {Key} de emissão incerta não adotado: {Reason} Fica para a próxima rodada.",
                    keys[i], e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Falha ao procurar a nota da tentativa anterior do documento próprio (contra-nota ou devolução) {Key}.", keys[i]);
            }
        }
    }

    /// <summary>
    /// Uma contra-nota de emissão incerta: escopo próprio, a trava <c>nfe:{Key}</c> uma vez e, sob ela,
    /// <see cref="SapCounterNoteIssueService.AdoptPreviousAsync"/> (só adoção) e, adotou, o
    /// <see cref="SapCounterNoteStatusApplier"/> — os dois sem tomar a trava de novo.
    /// </summary>
    private Task AdoptCounterNoteAsync(Guid key, bool interactive, CancellationToken ct) =>
        UnderDocumentLockInScopeAsync(key, interactive, async sp =>
        {
            var note = await sp.GetRequiredService<AppDbContext>().PurchaseInvoices.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Key == key, ct);
            if (note is null)
                return; // excluída no meio da rodada

            // O ciclo já registra a adoção no log (AdoptionRequestAsync): aqui não se repete. A devolução (fatia 5) adota a
            // nota de crédito (ORPC) pelo serviço dela; a contra-nota, a nota de entrada.
            try
            {
                var adopted = PurchaseInvoiceSapTracking.IsPurchaseReturnKind(note)
                    ? await sp.GetRequiredService<SapPurchaseReturnIssueService>()
                        .AdoptPreviousAsync(note, SapInvoiceSyncService.SyncUser)
                    : await sp.GetRequiredService<SapCounterNoteIssueService>()
                        .AdoptPreviousAsync(note, SapInvoiceSyncService.SyncUser);
                if (!adopted)
                    return;
            }
            catch (SapCounterNoteIssueService.AdoptionRefusedException e)
            {
                // Ainda sob a trava: o aviso fica visível no documento (anti-objetivo "Pendente sem aviso").
                await WarnCounterNoteNotAdoptedAsync(sp, key, e, ct);
                if (interactive)
                    throw;
                return;
            }

            await sp.GetRequiredService<SapCounterNoteStatusApplier>().ApplyAsync(note, heldLock: true);
        });

    /// <summary>
    /// Grava <see cref="CounterNoteNotAdoptedMessage"/> no documento (já sob a trava, no escopo de quem chama), só se ele
    /// continua Pendente sem nota e só se o texto mudou: o mesmo texto não regrava nem alerta de novo no log. A adoção que
    /// der certo depois tira o aviso (a gravação da nota limpa o aviso).
    /// </summary>
    private async Task WarnCounterNoteNotAdoptedAsync(IServiceProvider sp, Guid key,
        SapCounterNoteIssueService.AdoptionRefusedException refusal, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var invoice = await db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Key == key, ct);
        if (invoice is not { InvoiceStatus: InvoiceStatus.Pending, SapDocEntry: null })
            return;

        var purchaseReturn = PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice);
        var template = purchaseReturn ? PurchaseReturnNotAdoptedMessage : CounterNoteNotAdoptedMessage;
        var noun = purchaseReturn ? "Devolução" : "Contra-nota";
        var text = Cut(string.Format(template, refusal.DocNum, refusal.Message));
        if (invoice.SapPendingReason == text)
        {
            logger.LogDebug("{Document} {Key}: aviso mantido — {Reason}", noun, key, text);
            return;
        }

        logger.LogWarning("{Document} {Key} de emissão incerta não adotada: {Reason}", noun, key, text);
        PurchaseInvoiceSapTracking.ClearPending(invoice);
        PurchaseInvoiceSapTracking.SetPending(invoice, text, clock.GetLocalNow().DateTime);
        await db.SaveChangesAsync(ct);
    }

    // ---------- B: Pendente com nota viva de uma tentativa anterior ----------

    private async Task SyncPendingAsync(CancellationToken ct)
    {
        if (requests is null)
            return;

        var cutoff = clock.GetLocalNow().DateTime - SapSalesInvoiceDraftService.ConversionSettleTime;
        var keys = await PendingCandidatesQuery(context, cutoff).ToListAsync(ct);
        for (var i = 0; i < keys.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await SyncPendingOneAsync(keys[i], interactive: false, ct);
            }
            catch (Exception e) when (IsSapUnavailable(e))
            {
                // Conectividade (Service Layer ou SAP sem resposta, banco do SAP fora — P6): um log só, os demais ficam para
                // a próxima rodada.
                logger.LogWarning(e,
                    "SAP indisponível: {Count} documento(s) de entrada com tentativa anterior ficam para a próxima rodada.",
                    keys.Count - i);
                break;
            }
            catch (DefaultException e) when (e.Message == SapSalesInvoiceDraftService.SapReadFailedMessage)
            {
                // Fatia 4 (P4): a regra do produtor rural (SapRuralProducerNoteRule, no PostsOnConfirmAsync) não leu o grupo
                // do parceiro no SAP e nunca decide às cegas. Não é falha do documento: fica para a próxima rodada.
                logger.LogWarning("Documento de entrada {Key}: {Reason} Fica para a próxima rodada.", keys[i], e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Falha ao procurar a nota de entrada da tentativa anterior do documento {Key}.", keys[i]);
            }
        }
    }

    private async Task SyncPendingOneAsync(Guid key, bool interactive, CancellationToken ct)
    {
        SapPurchaseInvoiceRef? live = null;
        var posts = false;
        string? currentReason = null;
        var pending = false;
        await RunInCompanyScopeAsync(async sp =>
        {
            var invoice = await sp.GetRequiredService<AppDbContext>().PurchaseInvoices.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Key == key, ct);
            if (invoice is not { InvoiceStatus: InvoiceStatus.Pending, SapDocEntry: null })
                return;
            pending = true;
            currentReason = invoice.SapPendingReason;
            posts = await sp.GetRequiredService<IPurchaseInvoiceErpDocument>().PostsOnConfirmAsync(invoice);
            live = await FindLiveNoteAsync(sp, invoice, ct);
        });

        if (!pending)
            return;

        if (live is null)
        {
            await ClearLiveNoteWarningAsync(key, currentReason, interactive, ct);
            return;
        }

        if (!posts)
        {
            // K5: filial desligada depois da tentativa — o Confirmar não adotaria (confirmaria sem a nota). Aviso visível.
            await WarnOnceAsync(key, currentReason, string.Format(BranchOffWithLiveNoteMessage, live.DocNum), interactive, ct);
            return;
        }

        try
        {
            // O Confirmar toma a trava do documento ele mesmo e, em modo SÓ ADOÇÃO (K1), adota a nota com as conferências das
            // Tasks 7/8 (linha a linha, fornecedor, chave, não vinculada a outro documento, nunca a cancelada) ou recusa: a
            // sincronização nunca lança uma nota nova. Fluxo do sistema: sem a amarração contábil.
            await RunInCompanyScopeAsync(sp => sp.GetRequiredService<PurchaseInvoicesConfirmService>()
                .ExecuteAsync(key, SapInvoiceSyncService.SyncUser, adoptOnly: true));
            logger.LogWarning("Nota de entrada {DocEntry} da tentativa anterior adotada pela sincronização no documento {Key}.",
                live.DocEntry, key);
        }
        catch (DefaultException e) when (SapPurchaseInvoicePostService.IsBusy(e))
        {
            if (interactive)
                throw;
            logger.LogInformation("Documento de entrada {Key} em uso por outra operação; fica para a próxima rodada.", key);
        }
        catch (NotFoundException)
        {
            // excluído no meio da rodada
        }
        catch (Exception e) when (e is DefaultException or BusinessException or ApplicationException)
        {
            // Aviso coerente: a nota pode ter deixado de estar viva entre a leitura e o Confirmar (cancelada no SAP) — então
            // não há nota viva a anunciar.
            if (!await IsStillLiveAsync(live.DocEntry, ct))
            {
                await ClearLiveNoteWarningAsync(key, currentReason, interactive, ct);
                return;
            }

            // Continua Pendente com o aviso; a próxima rodada tenta de novo (a recusa vem antes de qualquer pedido ao SAP).
            await WarnOnceAsync(key, currentReason, string.Format(LiveNoteNotConfirmedMessage, live.DocNum, e.Message),
                interactive, ct);
        }
    }

    /// <summary>A nota ainda está viva em OPCH? Leitura que falha: considera viva (o aviso é o lado seguro).</summary>
    private async Task<bool> IsStillLiveAsync(int docEntry, CancellationToken ct)
    {
        try
        {
            return await reader.FindByDocEntryAsync(docEntry, ct) is { IsLive: true };
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Nota de entrada {DocEntry} não relida depois da recusa da adoção.", docEntry);
            return true;
        }
    }

    /// <summary>Sem nota viva a anunciar: os avisos de nota viva (confirmação recusada, filial desligada) saem. Sem eles, nem a trava.</summary>
    private async Task ClearLiveNoteWarningAsync(Guid key, string? currentReason, bool interactive, CancellationToken ct)
    {
        if (!IsLiveNoteWarning(currentReason))
            return;

        await UnderDocumentLockAsync(key, interactive, async db =>
        {
            var invoice = await db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Key == key, ct);
            if (invoice is { InvoiceStatus: InvoiceStatus.Pending } && IsLiveNoteWarning(invoice.SapPendingReason))
            {
                PurchaseInvoiceSapTracking.ClearPending(invoice);
                await RestoreMotherWarningAsync(db, invoice, ct);
                await db.SaveChangesAsync(ct);
            }
        });
    }

    /// <summary>
    /// Aviso do ramo B no Pendente: o mesmo texto já gravado não pede a trava nem alerta no log (K6); texto novo → alerta e
    /// grava sob a trava.
    /// </summary>
    private async Task WarnOnceAsync(Guid key, string? currentReason, string reason, bool interactive, CancellationToken ct)
    {
        var text = Cut(reason);
        if (currentReason == text)
        {
            logger.LogDebug("Documento de entrada {Key}: aviso mantido — {Reason}", key, text);
            return;
        }

        logger.LogWarning("Documento de entrada {Key}: {Reason}", key, text);
        await WarnAsync(key, i => i.InvoiceStatus == InvoiceStatus.Pending && i.SapDocEntry == null, _ => text, interactive, ct);
    }

    /// <summary>
    /// A nota VIVA da tentativa anterior (ciclo aberto mais recente): a que os pedidos do ciclo registraram, a do esboço pelo
    /// <c>OPCH.draftKey</c> (SQL) e, só com a Service Layer disponível e liberada pela guarda de ambiente, a da referência.
    /// Toda candidata é relida em OPCH pelo DocEntry e só vale viva. Falha de leitura sobe.
    /// </summary>
    private async Task<SapPurchaseInvoiceRef?> FindLiveNoteAsync(IServiceProvider sp, PurchaseInvoice invoice,
        CancellationToken ct)
    {
        if (await requests!.LastOpenCreateAsync(invoice.Key, RequestType) is not { } create)
            return null;

        var conversion = await requests.LastOfReferenceAsync(invoice.Key, SapRequestOperation.ConvertDraft, RequestType,
            create.Reference);
        var candidates = new List<int>();
        if (create.SapDocEntry is { } created) candidates.Add(created);
        if (conversion?.SapDocEntry is { } converted) candidates.Add(converted);

        if ((create.SapDraftEntry ?? conversion?.SapDraftEntry) is { } draftEntry
            && sp.GetService<SapInvoiceDraftKeyLookup>() is { } lookup
            && await lookup.FindPurchaseInvoicesByDraftKeyAsync(draftEntry, ct) is { } byDraftKey)
            candidates.AddRange(byDraftKey.LiveInvoices.Select(i => i.DocEntry));

        if (serviceLayer is not null && serviceLayerOptions?.WriteBlockReason is null
            && await serviceLayer.FindDocumentByReferenceAsync(SapMarketingDocument.PurchaseInvoice, create.Reference,
                invoice.CardCode, ct) is { } byReference)
            candidates.Add(byReference.DocEntry);

        foreach (var docEntry in candidates.Distinct())
            if (await reader.FindByDocEntryAsync(docEntry, ct) is { IsLive: true } live)
                return live;

        return null;
    }

    // ---------- "Atualizar situação" ----------

    /// <summary>
    /// "Atualizar situação": a mesma lógica da rodada para um documento, sem o tempo mínimo do ramo B (o Confirmar o aplica
    /// quando não há nota viva). Toma a trava da empresa, como o "Atualizar situação" da venda: a rodada e ele juntos
    /// estornariam o documento duas vezes.
    /// </summary>
    public async Task<PurchaseInvoiceSapStatusDto> RefreshOneAsync(Guid purchaseInvoiceKey, CancellationToken ct = default)
    {
        _company = companyContext.Current
                   ?? throw new InvalidOperationException(
                       "Atualizar situação sem empresa definida: não pode rodar no banco padrão.");

        var document = await LoadStatusAsync(purchaseInvoiceKey, ct);
        if (!document.Tracked)
            throw new DefaultException(NotPostedBySiagroMessage);
        if (document.SapDocEntry is null && !await HasOpenCycleAsync(purchaseInvoiceKey, document.RequestType))
        {
            // RR9: Pendente com aviso e sem ciclo aberto (a nota foi cancelada no SAP e a sincronização devolveu o documento):
            // já foi ao SAP — responde a situação atual, sem mexer em nada. A recusa fica para quem nunca teve nada no SAP.
            if (document is { Status: InvoiceStatus.Pending, SapPendingReason: not null })
                return new PurchaseInvoiceSapStatusDto(document.Status.ToString()!, null, document.SapDocNum,
                    document.SapPendingReason);
            throw new DefaultException(NotPostedBySiagroMessage);
        }

        IAsyncDisposable? acquired;
        try
        {
            acquired = await syncLock.TryAcquireAsync(_company.Code, ct);
        }
        catch (Exception e) when (e is DbException or TimeoutException)
        {
            logger.LogWarning(e, "Atualizar situação do documento de entrada {Key}: trava indisponível.", purchaseInvoiceKey);
            throw new DefaultException(SapInvoiceSyncService.LockUnavailableMessage);
        }

        await using (var held = acquired)
        {
            if (held is null)
                throw new DefaultException(SapInvoiceSyncService.BusyMessage);

            if (document.CounterNote)
            {
                // Fatia 4 (e a devolução da fatia 5): a contra-nota segue o ramo C (o ramo A da fatia 3 nunca a estorna). Com nota no SAP, o retorno
                // da NF-e; Pendente sem nota e com ciclo aberto, a adoção da tentativa anterior (sem o tempo mínimo da
                // rodada; recusa da adoção sobe ao usuário).
                try
                {
                    // Task 14: "Cancelar NF-e" do Siagro em aberto continua primeiro (a máquina toma a trava nfe:{Key}
                    // sozinha; ocupada, recusa com a mensagem de documento em uso). Ainda aberto, o retorno abaixo não mexe.
                    if (document.SapDocEntry is not null && requests is not null
                        && await SapPurchaseInvoiceCancelService.HasOpenRequestAsync(requests, purchaseInvoiceKey,
                            document.Status, document.RequestType))
                        await ContinueSiagroCancellationAsync(purchaseInvoiceKey, ct);

                    if (document.SapDocEntry is not null)
                        await ApplyCounterNoteAsync(purchaseInvoiceKey, interactive: true, ct);
                    else if (document.Status == InvoiceStatus.Pending)
                        await AdoptCounterNoteAsync(purchaseInvoiceKey, interactive: true, ct);
                }
                catch (Exception e) when (IsSapUnavailable(e))
                {
                    logger.LogWarning(e, "Atualizar situação da {Document} {Key}: SAP indisponível.",
                        document.RequestType == SapRequestDocumentType.PurchaseReturn ? "devolução" : "contra-nota",
                        purchaseInvoiceKey);
                    throw new DefaultException(SapInvoiceSyncService.SapUnavailableMessage);
                }
            }
            else if (await ConfirmedCandidatesQuery(context, purchaseInvoiceKey).FirstOrDefaultAsync(ct) is { } row)
            {
                SapPurchaseInvoiceRef? note;
                try
                {
                    note = await reader.FindByDocEntryAsync(row.DocEntry, ct);
                }
                catch (Exception e) when (IsSapUnavailable(e))
                {
                    logger.LogWarning(e, "Atualizar situação do documento de entrada {Key}: SAP indisponível.", purchaseInvoiceKey);
                    throw new DefaultException(SapInvoiceSyncService.SapUnavailableMessage);
                }

                try
                {
                    await SyncConfirmedOneAsync(row, note, interactive: true, ct);
                }
                catch (Exception e) when (IsSapUnavailable(e))
                {
                    logger.LogWarning(e, "Atualizar situação do documento de entrada {Key}: SAP indisponível.", purchaseInvoiceKey);
                    throw new DefaultException(SapInvoiceSyncService.SapUnavailableMessage);
                }
            }
            else if (document is { Status: InvoiceStatus.Pending, SapDocEntry: null })
            {
                try
                {
                    await SyncPendingOneAsync(purchaseInvoiceKey, interactive: true, ct);
                }
                catch (Exception e) when (IsSapUnavailable(e))
                {
                    logger.LogWarning(e, "Atualizar situação do documento de entrada {Key}: SAP indisponível.", purchaseInvoiceKey);
                    throw new DefaultException(SapInvoiceSyncService.SapUnavailableMessage);
                }
            }
        }

        var current = await LoadStatusAsync(purchaseInvoiceKey, ct);
        return new PurchaseInvoiceSapStatusDto(current.Status?.ToString() ?? string.Empty, current.SapDocEntry,
            current.SapDocNum, current.SapPendingReason);
    }

    /// <summary>
    /// Continua o "Cancelar NF-e" da contra-nota pelo <see cref="SapPurchaseInvoiceCancelService"/> do escopo (opcional:
    /// só existe com a API do TaxPlus), com o SAP só se a Service Layer pode ser usada.
    /// </summary>
    private Task ContinueSiagroCancellationAsync(Guid key, CancellationToken ct)
    {
        var callSap = serviceLayer is not null && requests is not null && serviceLayerOptions?.WriteBlockReason is null;
        return RunInCompanyScopeAsync(sp =>
            sp.GetService<SapPurchaseInvoiceCancelService>()?.ContinueInRoundAsync(key, callSap, ct) ?? Task.CompletedTask);
    }

    /// <param name="Tracked">Terceiro acompanhado (fatia 3), contra-nota do produtor (fatia 4) ou devolução (fatia 5).</param>
    /// <param name="CounterNote">Segue o ramo C: contra-nota ou devolução de compra.</param>
    /// <param name="RequestType">Tipo do ciclo no registro de pedidos.</param>
    private sealed record StatusRow(InvoiceStatus? Status, int? SapDocEntry, int? SapDocNum, string? SapPendingReason,
        bool Tracked, bool CounterNote, SapRequestDocumentType RequestType);

    private async Task<StatusRow> LoadStatusAsync(Guid key, CancellationToken ct)
    {
        context.ChangeTracker.Clear();
        var invoice = await context.PurchaseInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Key == key, ct)
                      ?? throw new NotFoundException("Documento de entrada não encontrado.");
        var purchaseReturn = PurchaseInvoiceSapTracking.IsPurchaseReturnKind(invoice);
        var counterNote = PurchaseInvoiceSapTracking.IsCounterNoteKind(invoice) || purchaseReturn;
        return new StatusRow(invoice.InvoiceStatus, invoice.SapDocEntry, invoice.SapDocNum, invoice.SapPendingReason,
            PurchaseInvoiceSapTracking.IsTrackedKind(invoice) || counterNote, counterNote,
            purchaseReturn ? SapRequestDocumentType.PurchaseReturn : RequestType);
    }

    private async Task<bool> HasOpenCycleAsync(Guid key, SapRequestDocumentType documentType) =>
        requests is not null && await requests.LastOpenCreateAsync(key, documentType) is not null;

    // ---------- avisos e trava ----------

    /// <summary>
    /// Grava o aviso no documento, sob a trava dele, relendo-o: só se ele ainda está no estado esperado
    /// (<paramref name="stillApplies"/>) e só se o texto mudou. Texto novo → a hora da detecção recomeça; o mesmo texto não
    /// regrava (a primeira detecção fica).
    /// </summary>
    private Task WarnAsync(Guid key, Func<PurchaseInvoice, bool> stillApplies, Func<PurchaseInvoice, string> reasonOf,
        bool interactive, CancellationToken ct) =>
        UnderDocumentLockAsync(key, interactive, async db =>
        {
            var invoice = await db.PurchaseInvoices.FirstOrDefaultAsync(i => i.Key == key, ct);
            if (invoice is null || !stillApplies(invoice))
                return;

            var reason = Cut(reasonOf(invoice));
            if (invoice.SapPendingReason == reason)
                return;

            if (invoice.SapPendingReason is { } previous)
                logger.LogInformation("Aviso do documento de entrada {Key} trocado: \"{Previous}\" → \"{Reason}\".", key,
                    previous, reason);
            PurchaseInvoiceSapTracking.ClearPending(invoice);
            PurchaseInvoiceSapTracking.SetPending(invoice, reason, clock.GetLocalNow().DateTime);
            await db.SaveChangesAsync(ct);
        });

    /// <summary>
    /// Roda <paramref name="work"/> num escopo próprio com a trava <c>nfe:{Key}</c> tomada pela porta do escopo. Ocupada →
    /// o documento fica para a próxima rodada (no "Atualizar situação", a recusa <see cref="SapPurchaseInvoicePostService.BusyMessage"/>).
    /// </summary>
    private Task UnderDocumentLockAsync(Guid key, bool interactive, Func<AppDbContext, Task> work) =>
        UnderDocumentLockInScopeAsync(key, interactive, sp => work(sp.GetRequiredService<AppDbContext>()));

    private Task UnderDocumentLockInScopeAsync(Guid key, bool interactive, Func<IServiceProvider, Task> work) =>
        RunInCompanyScopeAsync(async sp =>
        {
            IAsyncDisposable? held;
            try
            {
                held = await sp.GetRequiredService<IPurchaseInvoiceErpDocument>().LockAsync(key);
            }
            catch (DefaultException e) when (SapPurchaseInvoicePostService.IsBusy(e))
            {
                if (interactive)
                    throw;
                logger.LogInformation("Documento de entrada {Key} em uso por outra operação; fica para a próxima rodada.", key);
                return;
            }

            await using (held)
                await work(sp);
        });

    /// <summary>
    /// Falha de leitura do SAP ou da Service Layer (banco, tempo, conexão, a marca de indisponível do cliente): no "Atualizar
    /// situação" vira <see cref="SapInvoiceSyncService.SapUnavailableMessage"/>. Erro do próprio Siagro sobe como é (K7).
    /// </summary>
    private static bool IsSapUnavailable(Exception e) =>
        e is not OperationCanceledException && (e is DbException || SapServiceLayerError.StopsTheRound(e));

    /// <summary>Aviso deste ramo A que sai com a nota viva: nota não achada e nota cancelada (as duas versões).</summary>
    private static bool IsOwnConfirmedWarning(string? reason) =>
        MatchesTemplate(reason, NoteNotFoundMessage) || IsCancelledWarning(reason);

    private static bool IsCancelledWarning(string? reason) => StartsLike(reason, CancelledInSapMessage);

    private static bool IsTaxWarning(string? reason) => reason == SapPurchaseInvoicePostService.TaxReadFailedMessage;

    private static bool IsTwoLiveNotesWarning(string? reason) =>
        StartsLike(reason, SapPurchaseInvoicePostService.TwoLiveNotesMessage);

    /// <summary>
    /// Avisos de nota viva de tentativa anterior no Pendente (confirmação recusada, filial desligada). Também o Confirmar
    /// sem lançamento no ERP os tira (P7).
    /// </summary>
    internal static bool IsLiveNoteWarning(string? reason) =>
        StartsLike(reason, LiveNoteNotConfirmedMessage) || MatchesTemplate(reason, BranchOffWithLiveNoteMessage);

    /// <summary>O texto começa como o modelo até o primeiro marcador (<c>{0...}</c>).</summary>
    private static bool StartsLike(string? reason, string template) =>
        reason is not null && reason.StartsWith(template[..template.IndexOf('{')], StringComparison.Ordinal);

    /// <summary>O texto é o modelo de um marcador só com qualquer valor no lugar dele.</summary>
    private static bool MatchesTemplate(string? reason, string template)
    {
        var open = template.IndexOf('{');
        var suffix = template[(template.IndexOf('}') + 1)..];
        return reason is not null && reason.Length >= open + suffix.Length
               && reason.StartsWith(template[..open], StringComparison.Ordinal)
               && reason.EndsWith(suffix, StringComparison.Ordinal);
    }

    private static string Cut(string reason) =>
        reason.Length > PurchaseInvoiceSapTracking.PendingReasonMaxLength
            ? reason[..PurchaseInvoiceSapTracking.PendingReasonMaxLength]
            : reason;

    /// <summary>Escopo de DI novo na empresa da execução: ambiente + explícita, como em <see cref="SapInvoiceSyncService"/>.</summary>
    private async Task RunInCompanyScopeAsync(Func<IServiceProvider, Task> work)
    {
        using var _ = CompanyAmbient.Use(_company.Code);
        using var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<ICompanyContext>().Set(_company);
        await work(scope.ServiceProvider);
    }
}
