using System.Globalization;
using System.Text.RegularExpressions;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Linha da nota de saída no SAP (INV1) que a devolução referencia: número da linha, item e quantidade.</summary>
public sealed record SapInvoiceLineRef(int LineNum, string? ItemCode, decimal Quantity);

/// <summary>
/// Monta o esboço da nota de crédito da devolução de venda (GAC-1226 fatia 2, spec §7.1 e §7.3). Função pura, como
/// <see cref="SapSalesInvoiceDraftBuilder"/>: não acessa banco nem rede. Quantidade e preço saem como estão na linha da
/// devolução (o mesmo que a venda faz); imposto e CFOP quem decide é o SAP pela natureza (<c>Usage</c>, obrigatória).
/// </summary>
/// <remarks>
/// <b>Baseado</b> (nota própria): linhas <c>BaseType 13</c> na nota de saída da venda, achadas pelo item, sem item nem
/// preço (o SAP copia da nota). <b>Externo</b> (nota do cliente): sequência <c>-2</c>, número/série/modelo/data e chave
/// da nota do cliente, linhas por item e preço, sem base. O SAP copia o <c>Comments</c> do esboço baseado para o
/// <c>TaxExtension.NFRef</c> (sondagem real, §4.1): o texto leva só a referência e o texto da própria devolução.
/// </remarks>
public static class SapSalesReturnDraftBuilder
{
    public const string OriginLineNotFoundMessage = "A linha do produto {0} não foi localizada na nota {1} do SAP.";

    public const string OriginLineAmbiguousMessage =
        "O produto {0} aparece em mais de uma linha da nota {1} do SAP: não há como saber qual linha a devolução devolve.";

    public const string MissingUsageMessage =
        "A devolução do documento {0} não tem natureza de operação: confira a natureza na venda de origem.";

    public const string MissingItemMessage = "A devolução do documento {0} tem linha sem produto.";

    /// <summary>Tipo de objeto da nota de saída do SAP (<c>oInvoices</c>), o <c>BaseType</c> das linhas baseadas.</summary>
    private const int InvoiceObjectType = 13;

    /// <summary>Sequência "externa" do SAP: o número é o da nota do cliente.</summary>
    private const int ExternalSequenceCode = -2;

    /// <summary>Modelo fiscal "39" = NF-e (55) no SAP.</summary>
    private const string NfeSequenceModel = "39";

    /// <summary>Mesmo limite do <c>Comments</c> da venda.</summary>
    private const int CommentsMaxLength = 254;

    private static readonly string CreditNotes = SapMarketingDocumentInfo.DocObjectCode(SapMarketingDocument.CreditMemo);

    /// <summary>
    /// Esboço baseado (nota própria). <paramref name="originLines"/>: linhas da nota de saída no SAP. Cada linha da
    /// devolução casa com a linha da nota de mesmo item; nenhuma ou mais de uma recusa, e nada é montado.
    /// </summary>
    /// <param name="documentDate">Esboço recriado pelo "Transmitir NF-e" (revisão final D1): <c>DocDate</c>,
    /// <c>TaxDate</c> e <c>DocDueDate</c> = esta data (hoje). Nula (confirmação da devolução): <c>DocDate</c> = data da
    /// devolução, sem as outras duas.</param>
    /// <param name="vehicleState">UF do veículo da devolução (o mesmo campo que a venda envia).</param>
    /// <remarks>
    /// Transporte e pesos (<c>TaxExtension</c>) vão como na venda, pelos mesmos campos, com os valores da PRÓPRIA devolução:
    /// sem eles o SAP herda os da nota de origem e a NF-e de devolução de 300 KG saía com o peso da venda inteira (teste no
    /// SAP real, 01/12/2026 — rodada residual R3).
    /// </remarks>
    public static SapDraftRequest BuildBased(SalesInvoice returnInvoice, SalesInvoice origin, Branch branch,
        IReadOnlyList<SapInvoiceLineRef> originLines, string reference, string? loadCode, DateOnly? documentDate = null,
        string? vehicleState = null)
    {
        var (branchId, warehouse) = EnsureBranch(branch);
        var sequence = branch.SapNfSequenceCode
                       ?? throw new DefaultException($"A filial {branch.Code} está sem a sequência de NF do SAP configurada.");

        if (origin.SapDocEntry is not { } baseEntry)
            throw new DefaultException($"O documento {origin.InvoiceNumber} não tem nota de saída no SAP para a devolução se basear.");

        var docDate = CheckedDocDate(returnInvoice, origin);
        var dated = documentDate is { } date ? Iso(date) : null;
        var noteNumber = OriginNoteText(origin);

        var lines = new List<SapDraftLine>();
        foreach (var item in returnInvoice.Items)
        {
            var usage = Usage(item, origin, returnInvoice);
            var matches = originLines.Where(l => string.Equals(l.ItemCode, item.ItemCode, StringComparison.Ordinal)).ToList();

            if (matches.Count == 0)
                throw new DefaultException(string.Format(OriginLineNotFoundMessage, item.ItemCode, noteNumber));
            if (matches.Count > 1)
                throw new DefaultException(string.Format(OriginLineAmbiguousMessage, item.ItemCode, noteNumber));

            lines.Add(SapDraftLine.Based(InvoiceObjectType, baseEntry, matches[0].LineNum, item.Quantity, warehouse, usage));
        }

        var comments = SapSalesInvoiceDraftBuilder.Comments(reference, returnInvoice.InvoiceNumber, loadCode);
        var own = OneLine(returnInvoice.Comments);
        if (own.Length > 0)
            comments = Cut($"{comments} {own}");

        return new SapDraftRequest(
            DocObjectCode: CreditNotes,
            CardCode: returnInvoice.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: dated ?? docDate,
            SequenceCode: sequence,
            PaymentGroupCode: null,
            Comments: comments,
            ClosingRemarks: FiscalReturnText(returnInvoice),
            TaxExtension: new SapDraftTaxExtension(
                SapSalesInvoiceDraftBuilder.Incoterms(returnInvoice.FreightTerms),
                SapSalesInvoiceDraftBuilder.NullIfBlank(returnInvoice.TruckingCompanyCode),
                SapSalesInvoiceDraftBuilder.NullIfBlank(returnInvoice.TruckCode),
                SapSalesInvoiceDraftBuilder.NullIfBlank(vehicleState),
                returnInvoice.NetWeight,
                returnInvoice.GrossWeight),
            DocumentLines: lines,
            TaxDate: dated,
            DocDueDate: dated);
    }

    /// <summary>
    /// Esboço externo (nota do cliente, "Informar Nota Fiscal" em SAPB1). Número e série vão como o SAP os guarda: o
    /// número inteiro (sem zeros à esquerda) e a série sem zeros à esquerda ("007" → "7").
    /// </summary>
    /// <param name="postingDate">Data do lançamento no SAP (<c>DocDate</c>): hoje (revisão final D1). A data de emissão
    /// da nota do cliente vai no <c>TaxDate</c> — como no exemplo real do SAP, as duas datas diferem.</param>
    /// <param name="origin">Venda que a nota do cliente devolve; nula na devolução do cliente sem NF de origem no Siagro
    /// (o texto não cita a NF e as recusas nomeiam o próprio documento).</param>
    public static SapDraftRequest BuildExternal(SalesInvoice returnInvoice, SalesInvoice? origin, Branch branch,
        InformTaxDocumentRequest taxDocument, string reference, DateOnly postingDate)
    {
        var (branchId, warehouse) = EnsureBranch(branch);
        CheckedDocDate(returnInvoice, origin);
        var docDate = Iso(postingDate);

        if (!int.TryParse(taxDocument.Number?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw new DefaultException($"O número da nota informada ({taxDocument.Number}) não é numérico.");

        var series = taxDocument.Series?.Trim() ?? string.Empty;
        if (series.Length == 0 || !series.All(char.IsAsciiDigit))
            throw new DefaultException($"A série da nota informada ({taxDocument.Series}) não é numérica.");
        series = series.TrimStart('0');
        if (series.Length == 0) series = "0";

        var lines = returnInvoice.Items
            .Select(item => SapDraftLine.Priced(item.ItemCode!, item.Quantity, item.UnitPrice, warehouse, Usage(item, origin, returnInvoice)))
            .ToList();

        var baseComments = SapSalesInvoiceDraftBuilder.Comments(reference, returnInvoice.InvoiceNumber, null);
        var comments = Cut(origin is null ? baseComments : $"{baseComments} DEV REF NF {OriginNoteText(origin)}.");

        return new SapDraftRequest(
            DocObjectCode: CreditNotes,
            CardCode: returnInvoice.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: docDate,
            SequenceCode: ExternalSequenceCode,
            PaymentGroupCode: null,
            Comments: comments,
            // Texto fiscal da devolução do cliente (FiscalReturn), no mesmo campo e pela mesma regra da devolução fiscal
            // própria (S-3 da conferência real: a ORIN saía com Footer NULL). A devolução física segue sem ele.
            ClosingRemarks: FiscalReturnText(returnInvoice),
            TaxExtension: null,
            DocumentLines: lines,
            TaxDate: taxDocument.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            SequenceSerial: number,
            SeriesString: series,
            SequenceModel: NfeSequenceModel,
            UserFields: new Dictionary<string, object> { ["U_ChaveAcesso"] = taxDocument.AccessKey });
    }

    private static (int BranchId, string Warehouse) EnsureBranch(Branch branch)
    {
        if (!int.TryParse(branch.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            throw new DefaultException($"A filial {branch.Code} não corresponde a uma filial do SAP.");

        if (string.IsNullOrWhiteSpace(branch.SapWarehouseCode))
            throw new DefaultException($"A filial {branch.Code} está sem o depósito do SAP configurado.");

        return (branchId, branch.SapWarehouseCode);
    }

    private static string CheckedDocDate(SalesInvoice returnInvoice, SalesInvoice? origin)
    {
        if (returnInvoice.Items.Count == 0)
            throw new DefaultException($"A devolução {returnInvoice.InvoiceNumber} não tem itens.");

        if (returnInvoice.Items.Any(i => string.IsNullOrWhiteSpace(i.ItemCode)))
            throw new DefaultException(string.Format(MissingItemMessage, (origin ?? returnInvoice).InvoiceNumber));

        return returnInvoice.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
               ?? throw new DefaultException("O documento está sem data.");
    }

    /// <summary>
    /// Texto ao contribuinte da devolução fiscal (GAC-1226 parte A: "DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº …",
    /// editável) no mesmo campo do complemento (<see cref="SapSalesComplementDraftBuilder"/>), as informações
    /// complementares da NF-e. A devolução FÍSICA segue sem ele: o payload dela não muda. Vale para os dois esboços: o
    /// baseado (devolução fiscal própria) e o externo (devolução do cliente, parte B).
    /// </summary>
    private static string? FiscalReturnText(SalesInvoice returnInvoice) =>
        returnInvoice.InvoiceType == SalesInvoiceType.FiscalReturn && !string.IsNullOrWhiteSpace(returnInvoice.TaxPayerComments)
            ? returnInvoice.TaxPayerComments
            : null;

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static int Usage(SalesInvoiceItem item, SalesInvoice? origin, SalesInvoice returnInvoice) =>
        item.UsageCode ?? throw new DefaultException(string.Format(MissingUsageMessage, (origin ?? returnInvoice).InvoiceNumber));

    /// <summary>Número da nota de saída como o SAP o mostra (sem zeros à esquerda); sem número, o DocEntry.</summary>
    private static string OriginNoteText(SalesInvoice origin)
    {
        var number = origin.TaxDocumentNumber?.Trim().TrimStart('0');
        return string.IsNullOrEmpty(number) ? origin.SapDocEntry?.ToString(CultureInfo.InvariantCulture) ?? "-" : number;
    }

    /// <summary>Texto da devolução em uma linha só (quebras e espaços repetidos viram um espaço).</summary>
    private static string OneLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : Regex.Replace(text, @"\s+", " ").Trim();

    private static string Cut(string text) => text.Length <= CommentsMaxLength ? text : text[..CommentsMaxLength];
}
