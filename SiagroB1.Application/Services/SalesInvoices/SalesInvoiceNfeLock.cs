using Microsoft.EntityFrameworkCore.ChangeTracking;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// Travas do documento de saída com NF-e STANDALONE (spec §9.4 + decisão P11). Todas agem pelo
/// <see cref="SalesInvoice.NfeStatus"/>, que fica <c>None</c> para sempre na MH Agro (chave desligada) e, em SAPB1, nos
/// documentos que não são emitidos pelo Siagro no SAP — esses seguem como antes. Em SAPB1, o documento de filial ligada
/// ao envio ao SAP (GAC-1226 parte B) ganha NfeStatus pela nota do SAP e passa pelas travas.
/// </summary>
public static class SalesInvoiceNfeLock
{
    /// <summary>Campos do cabeçalho que vão para o XML.</summary>
    private static readonly string[] HeaderFiscalFields =
    [
        nameof(SalesInvoice.BranchCode), nameof(SalesInvoice.CardCode), nameof(SalesInvoice.InvoiceDate),
        nameof(SalesInvoice.InvoiceType), nameof(SalesInvoice.DeliveryCardCode), nameof(SalesInvoice.TruckingCompanyCode),
        nameof(SalesInvoice.TruckCode), nameof(SalesInvoice.FreightTerms), nameof(SalesInvoice.PaymentConditionCode),
        nameof(SalesInvoice.GrossWeight), nameof(SalesInvoice.NetWeight), nameof(SalesInvoice.TaxPayerComments),
        nameof(SalesInvoice.TaxComments), nameof(SalesInvoice.VolumeQuantity), nameof(SalesInvoice.VolumeSpecies),
        nameof(SalesInvoice.VolumeBrand), nameof(SalesInvoice.VolumeNumbering), nameof(SalesInvoice.TaxDocumentKind),
    ];

    /// <summary>Campos da linha que vão para o XML (a Conferência de entregas mexe em outros).</summary>
    private static readonly string[] ItemFiscalFields =
    [
        nameof(SalesInvoiceItem.ItemCode), nameof(SalesInvoiceItem.UnitOfMeasureCode), nameof(SalesInvoiceItem.Quantity),
        nameof(SalesInvoiceItem.UnitPrice), nameof(SalesInvoiceItem.UsageCode), nameof(SalesInvoiceItem.FreightValue),
        nameof(SalesInvoiceItem.InsuranceValue), nameof(SalesInvoiceItem.DiscountValue), nameof(SalesInvoiceItem.OtherExpensesValue),
        nameof(SalesInvoiceItem.CustomerOrderNumber), nameof(SalesInvoiceItem.CustomerOrderItem),
    ];

    /// <summary>Campos que só a emissão escreve.</summary>
    private static readonly string[] IssuanceFields =
    [
        nameof(SalesInvoice.NfeStatus), nameof(SalesInvoice.NfeEnvironment), nameof(SalesInvoice.NfeRandomCode),
        nameof(SalesInvoice.NfeProtocol), nameof(SalesInvoice.NfeAuthorizedAt), nameof(SalesInvoice.NfeStatusCode),
        nameof(SalesInvoice.NfeStatusReason), nameof(SalesInvoice.NfeConfirmationError),
        nameof(SalesInvoice.NfeCancellationProtocol), nameof(SalesInvoice.NfeCancelledAt),
        nameof(SalesInvoice.NfeCancellationReason), nameof(SalesInvoice.NfeCancellationError),
    ];

    /// <summary>Número, série e chave: depois da primeira emissão, também só a emissão escreve.</summary>
    private static readonly string[] TaxDocumentFields =
    [
        nameof(SalesInvoice.TaxDocumentNumber), nameof(SalesInvoice.TaxDocumentSeries), nameof(SalesInvoice.ChaveNFe),
    ];

    /// <summary>Campos do vínculo com a invoice do SAP: do servidor, nunca do corpo (GAC-1226).</summary>
    private static readonly string[] SapLinkFields =
    [
        nameof(SalesInvoice.SapDocEntry), nameof(SalesInvoice.SapDocNum), nameof(SalesInvoice.SapCancelPending),
        nameof(SalesInvoice.SapCancelPendingReason), nameof(SalesInvoice.SapCancelDetectedAt),
        nameof(SalesInvoice.SapLinkType), nameof(SalesInvoice.SapDraftEntry),
    ];

    /// <summary>Gravado com vínculo a uma invoice de venda do SAP.</summary>
    private static bool WasSapLinked(EntityEntry<SalesInvoice> entry) =>
        entry.OriginalValues[nameof(SalesInvoice.SapDocEntry)] is not null;

    /// <summary>Campos comerciais da linha que vêm da NF do SAP (GAC-1226): a conferência de entrega não os toca.</summary>
    private static readonly string[] SapLinkedItemFields =
    [
        nameof(SalesInvoiceItem.ItemCode), nameof(SalesInvoiceItem.Quantity), nameof(SalesInvoiceItem.UnitPrice),
    ];

    public const string SapLinkedTaxDocumentMessage = "Número, série e chave deste documento vêm da nota fiscal do SAP.";

    public const string SapLinkedLinesMessage =
        "Documento vinculado à nota fiscal do SAP: quantidade, preço e item não podem ser alterados.";

    public const string SapLinkedHeaderMessage =
        "Documento vinculado à nota fiscal do SAP: cliente, data e filial não podem ser alterados.";

    /// <summary>
    /// Cabeçalho que alimenta o recálculo de tributos (GAC-1226): no documento vinculado os totais têm de continuar
    /// batendo com a NF do SAP, então cliente, data e filial não mudam.
    /// </summary>
    private static readonly string[] SapLinkedHeaderFields =
    [
        nameof(SalesInvoice.CardCode), nameof(SalesInvoice.InvoiceDate), nameof(SalesInvoice.BranchCode),
    ];

    public const string ConfirmedMessage = "Documento confirmado: estorne a confirmação para alterar.";

    public const string SapIssuedInvoiceMessage =
        "A nota fiscal deste documento já existe no SAP: cancele a nota no SAP e o Siagro acompanha pela sincronização.";

    /// <summary>
    /// GAC-1226: <c>NfeStatusReason</c> do documento emitido pelo Siagro no SAP enquanto o cancelamento que o Siagro
    /// pediu ao TaxPlus está em aberto (o <c>NfeStatus</c> continua Autorizada). Fica aqui, ao lado das travas que o leem;
    /// o serviço de cancelamento do SAP o repete como <c>SapSalesInvoiceCancelService.RequestedReason</c>.
    /// </summary>
    public const string SiagroCancellationRequestedReason = "Cancelamento da NF-e solicitado ao TaxPlus. Aguardando a SEFAZ.";

    /// <summary>
    /// GAC-1226: segundo estado do mesmo pedido — a SEFAZ já cancelou a NF-e e falta cancelar a nota no SAP (recusa ou
    /// resultado incerto do SAP, ou documento recusado por regra de negócio). Também trava.
    /// </summary>
    public const string SiagroCancellationSapPendingReason =
        "NF-e cancelada na SEFAZ. Aguardando o cancelamento da nota no SAP.";

    public const string SiagroCancellationRequestedMessage =
        "O cancelamento da NF-e deste documento foi solicitado ao TaxPlus: aguarde e use Atualizar situação.";

    /// <summary>Cancelamento pedido pelo Siagro ao TaxPlus em aberto: nota no SAP e o retorno da espera.</summary>
    public static bool IsSiagroCancellationRequested(SalesInvoice invoice) =>
        IsSiagroCancellationRequested(invoice.SapDocEntry, invoice.NfeStatusReason);

    public static bool IsSiagroCancellationRequested(int? sapDocEntry, string? nfeStatusReason) =>
        sapDocEntry is not null
        && nfeStatusReason is SiagroCancellationRequestedReason or SiagroCancellationSapPendingReason;

    public const string SiagroIssuedTaxDocumentMessage =
        "Número, série e chave deste documento vêm do SAP: ele foi emitido pelo Siagro.";

    /// <summary>
    /// Confirmar e depois transmitir (spec 2026-10-06): com a regra da NF-e ativa, o documento Normal GRAVADO como
    /// Confirmado já baixou o contrato e é dele que a NF-e sai — até a transmissão, o que vai para o XML só muda
    /// estornando a confirmação. A devolução marcada para nota (GAC-1226, <paramref name="storedNfeReturn"/>) também:
    /// confirmada, ela já movimentou carga, contrato e a quantidade devolvida da venda, e a nota sai dela depois — editar
    /// descasaria os saldos. A devolução sem marca segue editável como sempre. Documento só fiscal (GAC-1226 parte A) também congela: o complemento e a devolução fiscal marcada já têm o esboço no SAP quando confirmados.
    /// <paramref name="gateActive"/> é a regra da filial gravada: false na MH Agro e, em SAPB1, nas filiais desligadas do
    /// envio da nota ao SAP (GAC-1226 parte B), que seguem editando o confirmado como antes; true nas filiais ligadas.
    /// </summary>
    public static bool IsConfirmedFrozen(
        InvoiceStatus? storedStatus, SalesInvoiceType storedType, bool gateActive, bool storedNfeReturn) =>
        gateActive && storedStatus == InvoiceStatus.Confirmed &&
        (storedType is SalesInvoiceType.Normal or SalesInvoiceType.Complement
         || (storedType.IsReturnDocument() && storedNfeReturn));

    /// <summary>Chamado DEPOIS do SetValues: compara o gravado com o que chegou.</summary>
    /// <param name="confirmedFrozen">Ver <see cref="IsConfirmedFrozen"/>.</param>
    public static void EnsureHeaderEditable(EntityEntry<SalesInvoice> entry, bool confirmedFrozen = false)
    {
        var status = (NfeStatus)entry.OriginalValues[nameof(SalesInvoice.NfeStatus)]!;

        if (status == NfeStatus.Processing)
            throw new DefaultException(NfeLockRules.ProcessingMessage);

        // Cancelamento pedido pelo Siagro ao TaxPlus em aberto (GAC-1226): travado como o "aguardando autorização".
        if (IsSiagroCancellationRequested((int?)entry.OriginalValues[nameof(SalesInvoice.SapDocEntry)],
                (string?)entry.OriginalValues[nameof(SalesInvoice.NfeStatusReason)]))
            throw new DefaultException(SiagroCancellationRequestedMessage);

        // Vinculado à NF do SAP (GAC-1226): a NF-e saiu no SAP; cliente, data e filial são os dela.
        if (WasSapLinked(entry) && NfeLockRules.AnyChanged(entry, SapLinkedHeaderFields))
            throw new DefaultException(SapLinkedHeaderMessage);

        if (NfeLockRules.IsFrozen(status) && NfeLockRules.AnyChanged(entry, HeaderFiscalFields))
            throw new DefaultException(NfeLockRules.FrozenMessage(status));

        // Número já reservado pela emissão (ex.: NF-e rejeitada): o documento é NF-e. Virar "Outro" deixaria o número
        // da série sem nota.
        if (entry.OriginalValues[nameof(SalesInvoice.NfeRandomCode)] is not null
            && NfeLockRules.AnyChanged(entry, [nameof(SalesInvoice.TaxDocumentKind)]))
            throw new DefaultException("Este documento já tem número de NF-e reservado: o tipo de documento não pode mudar.");

        if (confirmedFrozen && NfeLockRules.AnyChanged(entry, HeaderFiscalFields))
            throw new DefaultException(ConfirmedMessage);
    }

    /// <summary>O PATCH/PUT não escreve situação, protocolo, retorno — nem número/série/chave depois de emitir.</summary>
    public static void RestoreIssuanceFields(EntityEntry<SalesInvoice> entry)
    {
        // Emitido OU com número reservado (cNF gravado): o número já pertence à emissão. Devolução marcada para nota
        // (revisão final A-I1): número, série e chave são da NF-e própria ou do Informar Nota Fiscal (que confere dígito,
        // CNPJ e duplicidade) — nunca do corpo, nem com a nota informada nem com ela pendente.
        var emitted = (NfeStatus)entry.OriginalValues[nameof(SalesInvoice.NfeStatus)]! != NfeStatus.None
                      || entry.OriginalValues[nameof(SalesInvoice.NfeRandomCode)] is not null
                      || entry.OriginalValues[nameof(SalesInvoice.IsNfeReturn)] is true;
        var fields = emitted ? IssuanceFields.Concat(TaxDocumentFields) : IssuanceFields;

        NfeLockRules.Restore(entry, fields);

        // Vinculado à NF do SAP (GAC-1226): NfeStatus fica None (a NF-e saiu no SAP), então o teste acima não pega.
        // Número, série, chave, tipo e "sem nota" são os da NF do SAP e nunca mudam pelo PATCH/PUT.
        if (WasSapLinked(entry))
            NfeLockRules.Restore(entry, TaxDocumentFields.Concat(
                [nameof(SalesInvoice.TaxDocumentKind), nameof(SalesInvoice.WithoutTaxDocument)]));

        // A marca da devolução própria nasce no Devolver e nunca muda pela API.
        entry.Property(nameof(SalesInvoice.IsNfeReturn)).CurrentValue = entry.OriginalValues[nameof(SalesInvoice.IsNfeReturn)];

        // A nota informada do cliente só muda pelas ações Informar/Remover nota (GAC-1226 §6.4), nunca pelo corpo.
        entry.Property(nameof(SalesInvoice.TaxDocumentIssuedByThirdParty)).CurrentValue =
            entry.OriginalValues[nameof(SalesInvoice.TaxDocumentIssuedByThirdParty)];
        entry.Property(nameof(SalesInvoice.TaxDocumentIssueDate)).CurrentValue =
            entry.OriginalValues[nameof(SalesInvoice.TaxDocumentIssueDate)];

        // O vínculo com a recusa de carga nasce na recusa e nunca muda pela API.
        entry.Property(nameof(SalesInvoice.ShipmentLoadRefusalKey)).CurrentValue =
            entry.OriginalValues[nameof(SalesInvoice.ShipmentLoadRefusalKey)];
        entry.Property(nameof(SalesInvoice.RefusalStorageTransactionKey)).CurrentValue =
            entry.OriginalValues[nameof(SalesInvoice.RefusalStorageTransactionKey)];

        // O vínculo com a invoice do SAP (GAC-1226) só muda pela ação de vincular/desvincular.
        foreach (var field in SapLinkFields)
            entry.Property(field).CurrentValue = entry.OriginalValues[field];

        // Cobertura fiscal (GAC-1226): conferência da chave, cancelamento da nota no SAP e faturamento antecipado são do
        // servidor — nunca do corpo. O "antes" é o OriginalValues (no PATCH a entidade já chega mutada).
        foreach (var field in CoverageFields)
            entry.Property(field).CurrentValue = entry.OriginalValues[field];

        // Chave informada à mão trocada pelo corpo: a conferência no TaxPlus não vale mais (mesma regra de ChangeAccessKey).
        if (!Equals(entry.OriginalValues[nameof(SalesInvoice.ChaveNFe)], entry.Property(nameof(SalesInvoice.ChaveNFe)).CurrentValue))
            entry.Property(nameof(SalesInvoice.FiscalKeyVerifiedAt)).CurrentValue = null;
    }

    /// <summary>Campos da cobertura fiscal que só o servidor escreve.</summary>
    private static readonly string[] CoverageFields =
    [
        nameof(SalesInvoice.FiscalKeyVerifiedAt), nameof(SalesInvoice.SapNoteCancelledAt), nameof(SalesInvoice.IsAdvanceBilling),
    ];

    /// <summary>A criação nunca nasce emitida, venha o que vier no corpo.</summary>
    public static void ResetIssuanceFields(SalesInvoice invoice)
    {
        invoice.NfeStatus = NfeStatus.None;
        invoice.NfeEnvironment = null;
        invoice.NfeRandomCode = null;
        invoice.NfeProtocol = null;
        invoice.NfeAuthorizedAt = null;
        invoice.NfeStatusCode = null;
        invoice.NfeStatusReason = null;
        invoice.NfeConfirmationError = null;
        invoice.NfeCancellationProtocol = null;
        invoice.NfeCancelledAt = null;
        invoice.NfeCancellationReason = null;
        invoice.NfeCancellationError = null;
        invoice.TaxDocumentIssuedByThirdParty = false;
        invoice.TaxDocumentIssueDate = null;
        invoice.ShipmentLoadRefusalKey = null;
        invoice.RefusalStorageTransactionKey = null;
        invoice.SapDocEntry = null;
        invoice.SapDocNum = null;
        invoice.SapDraftEntry = null;
        invoice.SapLinkType = null;
        invoice.SapCancelPending = false;
        invoice.SapCancelPendingReason = null;
        invoice.SapCancelDetectedAt = null;
        invoice.FiscalKeyVerifiedAt = null;
        invoice.SapNoteCancelledAt = null;
        invoice.IsAdvanceBilling = false;
    }

    /// <summary>Chamado DEPOIS do SetValues da linha. A Conferência de entregas mexe em campos fora do XML e passa.</summary>
    /// <param name="confirmedFrozen">Ver <see cref="IsConfirmedFrozen"/>.</param>
    /// <param name="sapLinked">Documento vinculado a uma NF do SAP: item, quantidade e preço ficam travados.</param>
    /// <param name="siagroCancellationRequested">Ver <see cref="IsSiagroCancellationRequested(SalesInvoice)"/>.</param>
    public static void EnsureItemEditable(NfeStatus invoiceStatus, EntityEntry<SalesInvoiceItem> entry,
        bool confirmedFrozen = false, bool sapLinked = false, bool siagroCancellationRequested = false)
    {
        if (sapLinked && NfeLockRules.AnyChanged(entry, SapLinkedItemFields))
            throw new DefaultException(SapLinkedLinesMessage);

        if (invoiceStatus == NfeStatus.Processing)
            throw new DefaultException(NfeLockRules.ProcessingMessage);

        if (siagroCancellationRequested)
            throw new DefaultException(SiagroCancellationRequestedMessage);

        if (NfeLockRules.IsFrozen(invoiceStatus) && NfeLockRules.AnyChanged(entry, ItemFiscalFields))
            throw new DefaultException(NfeLockRules.FrozenMessage(invoiceStatus));

        if (confirmedFrozen && NfeLockRules.AnyChanged(entry, ItemFiscalFields))
            throw new DefaultException(ConfirmedMessage);
    }

    /// <summary>Incluir ou excluir linha.</summary>
    /// <param name="confirmedFrozen">Ver <see cref="IsConfirmedFrozen"/>.</param>
    /// <param name="sapLinked">Documento vinculado a uma NF do SAP: as linhas vêm da nota e não mudam.</param>
    public static void EnsureLinesChangeable(NfeStatus invoiceStatus, bool confirmedFrozen = false, bool sapLinked = false)
    {
        if (sapLinked)
            throw new DefaultException(SapLinkedLinesMessage);

        if (invoiceStatus == NfeStatus.Processing)
            throw new DefaultException(NfeLockRules.ProcessingMessage);

        if (NfeLockRules.IsFrozen(invoiceStatus))
            throw new DefaultException(NfeLockRules.FrozenMessage(invoiceStatus));

        if (confirmedFrozen)
            throw new DefaultException(ConfirmedMessage);
    }

    public static void EnsureDeletable(SalesInvoice invoice)
    {
        if (invoice.NfeStatus is NfeStatus.Processing or NfeStatus.Authorized or NfeStatus.Denied
            or NfeStatus.Cancelled or NfeStatus.Voided)
            throw new DefaultException(
                "Documento com NF-e em processamento, autorizada, denegada, cancelada ou inutilizada não pode ser excluído.");
    }

    public static void EnsureCancellable(SalesInvoice invoice)
    {
        switch (invoice.NfeStatus)
        {
            case NfeStatus.Processing:
                throw new DefaultException(NfeLockRules.ProcessingMessage);
            case NfeStatus.Authorized:
                throw new DefaultException(NfeLockRules.AuthorizedCancelMessage);
            case NfeStatus.Cancelled:
                throw new DefaultException(NfeLockRules.CancelledPendingMessage);
        }
    }

    /// <summary>
    /// GAC-1226 parte B: documento emitido pelo Siagro (com esboço) cuja nota já foi criada no SAP. Estornar, cancelar
    /// e excluir ficam bloqueados em QUALQUER NfeStatus, inclusive Rejeitada: o cancelamento é feito no SAP e chega
    /// pela sincronização (<c>CancelAfterNfeAsync</c>, que não passa por aqui). O documento do vínculo manual antigo
    /// tem <c>SapDocEntry</c> sem <c>SapDraftEntry</c> e segue com as travas de antes.
    /// </summary>
    public static void EnsureNoSapIssuedInvoice(SalesInvoice invoice)
    {
        if (invoice.SapDraftEntry is not null && invoice.SapDocEntry is not null)
            throw new DefaultException(SapIssuedInvoiceMessage);
    }

    /// <summary>
    /// GAC-1226 parte B: documento com esboço no SAP que ainda não virou nota não tem nota fiscal nenhuma. Recusar a
    /// carga dele o marcaria devolvido com o esboço vivo no SAP, que ainda poderia ser efetivado. O operador estorna a
    /// confirmação (apaga o esboço) ou transmite primeiro.
    /// </summary>
    public static void EnsureNoUntransmittedSapDraft(SalesInvoice invoice)
    {
        if (invoice.SapDraftEntry is not null && invoice.SapDocEntry is null)
            throw new DefaultException(
                $"O documento {invoice.InvoiceNumber} tem esboço no SAP e ainda não foi transmitido: " +
                "estorne a confirmação ou transmita a NF-e antes de recusar a carga.");

        // R20: nota do Siagro no SAP aguardando a SEFAZ. A recusa total devolveria o documento, que sai da
        // sincronização (só Pendente/Confirmado é acompanhado) e não receberia mais a autorização nem a rejeição.
        if (invoice.SapDraftEntry is not null && invoice.SapDocEntry is not null && invoice.NfeStatus == NfeStatus.Processing)
            throw new DefaultException(
                $"O documento {invoice.InvoiceNumber} está aguardando a autorização da NF-e no SAP: " +
                "use Atualizar situação e tente de novo depois de autorizada.");

        // GAC-1226: cancelamento pedido pelo Siagro ao TaxPlus em aberto. A recusa devolveria o documento, que sai da
        // sincronização e não acompanharia mais o cancelamento (nem a devolução de saldo dele).
        if (invoice.SapDraftEntry is not null && IsSiagroCancellationRequested(invoice))
            throw new DefaultException(
                $"O documento {invoice.InvoiceNumber} está com o cancelamento da NF-e solicitado ao TaxPlus: " +
                "aguarde a conclusão e use Atualizar situação.");
    }

    public static void EnsureManualTaxDocument(SalesInvoice invoice)
    {
        // Emitido pelo Siagro em SAPB1 (GAC-1226 parte B): número, série e chave vêm da nota do SAP, em qualquer
        // situação. Antes do teste do vínculo, que também pegaria o documento depois de efetivado.
        if (invoice.SapDraftEntry is not null)
            throw new DefaultException(SiagroIssuedTaxDocumentMessage);

        // Inclui "Sem NF" e limpar a NF: o vínculo desfaz-se excluindo ou cancelando o documento.
        if (invoice.IsSapLinked)
            throw new DefaultException(SapLinkedTaxDocumentMessage);

        if (invoice.IsNfeReturn)
            throw new DefaultException(
                "Número, série e chave da devolução vêm da emissão da NF-e pelo Siagro ou do Informar Nota Fiscal.");

        // O complemento de ICMS (spec 2026-10-18) também só existe como NF-e emitida pelo Siagro.
        if (invoice.InvoiceType == SalesInvoiceType.IcmsComplement)
            throw new DefaultException("Número, série e chave do complemento de ICMS vêm da emissão da NF-e pelo Siagro.");

        if (invoice.NfeStatus != NfeStatus.None || invoice.NfeRandomCode is not null)
            throw new DefaultException("Número, série e chave deste documento vêm da emissão da NF-e pelo Siagro.");
    }
}
