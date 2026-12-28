using System.Globalization;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta o esboço da nota de entrada de terceiro (A/P invoice, <c>oPurchaseInvoices</c>) que o SAP recebe pela Service
/// Layer (GAC-1226 fatia 3, spec §7). Função pura, como <see cref="SapSalesReturnDraftBuilder"/>: não acessa banco nem
/// rede. A nota é a do fornecedor: sequência externa (<c>-2</c>) com número, série, modelo "39" e chave, como a
/// devolução externa; linhas por item e preço, sem documento base. Imposto e CFOP quem decide é o SAP pela utilização.
/// </summary>
/// <remarks>
/// Quem garante que o documento é lançável (nota, data, linhas, encargos, unidade) é
/// <see cref="SapPurchaseInvoicePostingRules"/>, chamada antes; aqui só ficam as recusas de formato do que vai no JSON.
/// </remarks>
public static class SapPurchaseInvoiceDraftBuilder
{
    /// <summary>Sequência "externa" do SAP: o número é o da nota do fornecedor.</summary>
    private const int ExternalSequenceCode = -2;

    /// <summary>Modelo fiscal "39" = NF-e (55) no SAP.</summary>
    private const string NfeSequenceModel = "39";

    /// <summary>Marca da nota de entrega futura (NF mãe): <c>OPCH.isIns = 'Y'</c>.</summary>
    private const string ReserveInvoiceMark = "tYES";

    /// <summary>A referência da remessa à NF mãe (<c>PCH21</c>); o tipo de ligação é o do complemento da venda.</summary>
    private const string PurchaseInvoiceObjectType = "rot_PurchaseInvoice";

    private const string LinkReferenceType = "lrt_00";

    private static readonly string PurchaseInvoices = SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.PurchaseInvoice);

    /// <summary>
    /// Ordem das linhas do esboço — e por isso do PCH1.LineNum (0, 1, 2…): ItemCode, depois Key. Quem lê o imposto por
    /// linha de volta usa a mesma ordem para casar a linha do SAP com a do Siagro.
    /// </summary>
    public static IReadOnlyList<PurchaseInvoiceItem> Ordered(IEnumerable<PurchaseInvoiceItem> lines) =>
        lines.OrderBy(l => l.ItemCode, StringComparer.Ordinal).ThenBy(l => l.Key).ToList();

    /// <param name="orderedLines">As linhas na ordem de <see cref="Ordered"/>.</param>
    /// <param name="reference">Referência do pedido: o <c>Comments</c> é por onde o Siagro reencontra o esboço e a nota.</param>
    /// <param name="vehicleState">UF do veículo (o mesmo campo que a venda envia).</param>
    /// <param name="futureDelivery">Papel na entrega futura, quando ela está ligada: o gravado no documento não é lido aqui.
    /// <see cref="PurchaseFutureDeliveryRole.None"/> = o corpo da nota comum.</param>
    /// <param name="motherDocEntry">Só a remessa: DocEntry da NF mãe no SAP.</param>
    public static SapDraftRequest Build(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        Branch branch, string reference, string? vehicleState,
        PurchaseFutureDeliveryRole futureDelivery = PurchaseFutureDeliveryRole.None, int? motherDocEntry = null)
    {
        if (!int.TryParse(branch.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            throw new DefaultException($"A filial {branch.Code} não corresponde a uma filial do SAP.");

        if (string.IsNullOrWhiteSpace(branch.SapWarehouseCode))
            throw new DefaultException($"A filial {branch.Code} está sem o depósito do SAP configurado.");
        var warehouse = branch.SapWarehouseCode;

        if (orderedLines.Count == 0)
            throw new DefaultException($"O documento {invoice.InvoiceNumber} não tem itens.");

        // Mesmos textos da devolução externa (SapSalesReturnDraftBuilder.BuildExternal). int.TryParse também recusa o
        // número que não cabe em int (o SequenceSerial do SAP é inteiro).
        if (!int.TryParse(invoice.TaxDocumentNumber?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new DefaultException($"O número da nota informada ({invoice.TaxDocumentNumber}) não é numérico.");

        var series = invoice.TaxDocumentSeries?.Trim() ?? string.Empty;
        if (series.Length == 0 || !series.All(char.IsAsciiDigit))
            throw new DefaultException($"A série da nota informada ({invoice.TaxDocumentSeries}) não é numérica.");
        series = series.TrimStart('0');
        if (series.Length == 0) series = "0";

        // A chave sem espaço nenhum, como a guarda da chave a normaliza (SupplierNfeKeyGuard): o U_ChaveAcesso não pode
        // depender de as regras terem rodado antes.
        var accessKey = string.Concat((invoice.ChaveNFe ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));
        if (accessKey.Length == 0)
            throw new DefaultException(SapPurchaseInvoicePostingRules.MissingTaxDocumentMessage);

        if (invoice.IssueDate is not { } issueDate)
            throw new DefaultException("O documento está sem data.");

        // A data do estoque fiscal do Siagro (FiscalStockPeriodGuard.StockDate): a de entrada, ou a de emissão sem ela.
        var docDate = Iso(invoice.PostingDate ?? issueDate);

        var lines = orderedLines.Select((item, index) =>
        {
            if (string.IsNullOrWhiteSpace(item.ItemCode) || item.UsageCode is not { } usage)
                throw new DefaultException(string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, index + 1));
            return SapDraftLine.Priced(item.ItemCode.Trim(), item.Quantity, item.UnitPrice, warehouse, usage);
        }).ToList();

        IReadOnlyList<SapDraftDocumentReference>? references = futureDelivery == PurchaseFutureDeliveryRole.Remittance
            ?
            [
                new SapDraftDocumentReference(
                    motherDocEntry ?? throw new DefaultException(SapPurchaseInvoicePostingRules.MotherNotPostedMessage),
                    PurchaseInvoiceObjectType, LinkReferenceType)
            ]
            : null;

        return new SapDraftRequest(
            DocObjectCode: PurchaseInvoices,
            CardCode: invoice.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: docDate,
            SequenceCode: ExternalSequenceCode,
            // Em branco, o SAP usa a condição do fornecedor; aí o vencimento vai explícito (a data de entrada).
            PaymentGroupCode: invoice.PaymentConditionCode,
            Comments: SapSalesInvoiceDraftBuilder.Comments(reference, invoice.InvoiceNumber, null),
            ClosingRemarks: null,
            TaxExtension: TaxExtension(invoice, vehicleState),
            DocumentLines: lines,
            TaxDate: Iso(issueDate),
            DocDueDate: invoice.PaymentConditionCode is null ? docDate : null,
            SequenceSerial: number,
            SeriesString: series,
            SequenceModel: NfeSequenceModel,
            UserFields: new Dictionary<string, object> { ["U_ChaveAcesso"] = accessKey },
            DocumentReferences: references,
            ReserveInvoice: futureDelivery == PurchaseFutureDeliveryRole.Mother ? ReserveInvoiceMark : null);
    }

    /// <summary>Transporte e pesos do esboço; o mesmo da contra-nota do produtor (<see cref="SapCounterNoteDraftBuilder"/>).</summary>
    internal static SapDraftTaxExtension TaxExtension(PurchaseInvoice invoice, string? vehicleState) => new(
        SapSalesInvoiceDraftBuilder.Incoterms(invoice.FreightTerms),
        SapSalesInvoiceDraftBuilder.NullIfBlank(invoice.TruckingCompanyCode),
        SapSalesInvoiceDraftBuilder.NullIfBlank(invoice.TruckCode),
        SapSalesInvoiceDraftBuilder.NullIfBlank(vehicleState),
        invoice.NetWeight,
        invoice.GrossWeight);

    internal static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
