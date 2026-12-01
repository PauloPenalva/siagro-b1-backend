using System.Globalization;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta o esboço de nota de saída que o SAP recebe pela Service Layer (GAC-1226 parte B).
/// Função pura: não acessa banco nem rede. Quantidade e preço saem como estão na linha do
/// documento; o vencimento não é enviado; imposto e CFOP quem decide é o SAP pela natureza.
/// </summary>
public static class SapSalesInvoiceDraftBuilder
{
    /// <summary>Limite do campo Comments do SAP.</summary>
    private const int CommentsMaxLength = 254;

    /// <summary>Recusa o que o envio ao SAP ainda não cobre. Ordem: tipo, itens, moeda, natureza/condição.</summary>
    public static void EnsureSupported(SalesInvoice invoice, CurrencyType? contractCurrency)
    {
        if (invoice.InvoiceType != SalesInvoiceType.Normal || invoice.TaxDocumentKind != TaxDocumentKind.Nfe)
            throw new DefaultException("Só documento Normal do tipo NF-e é enviado ao SAP.");

        EnsureSingleItem(invoice);

        if (contractCurrency == CurrencyType.Usd)
            throw new DefaultException("Contrato em dólar ainda não é faturado pelo SAP a partir do Siagro.");

        if (invoice.Items.Single().UsageCode is null || invoice.PaymentConditionCode is null)
            throw new DefaultException("O documento está sem natureza de operação ou condição de pagamento do complemento fiscal.");
    }

    /// <summary>
    /// Texto de rastreio: <c>SIAGRO {reference} DOC {número} CARGA {carga}</c>. A referência vem
    /// sempre primeiro e nunca é cortada; o que passar de 254 caracteres perde o final.
    /// </summary>
    public static string Comments(string reference, string? invoiceNumber, string? loadCode)
    {
        // Erro de programação: a busca posterior depende do token "SIAGRO <referência>".
        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("A referência do esboço é obrigatória.", nameof(reference));

        var text = $"SIAGRO {reference}";
        if (!string.IsNullOrWhiteSpace(invoiceNumber)) text += $" DOC {invoiceNumber}";
        if (!string.IsNullOrWhiteSpace(loadCode)) text += $" CARGA {loadCode}";
        return text.Length <= CommentsMaxLength ? text : text[..CommentsMaxLength];
    }

    public static string Incoterms(FreightTerms terms) => terms switch
    {
        FreightTerms.Cif => "0",
        FreightTerms.Fob => "1",
        FreightTerms.Ter => "2",
        _ => "9"
    };

    private static void EnsureSingleItem(SalesInvoice invoice)
    {
        if (invoice.Items.Count != 1)
            throw new DefaultException("Documento com mais de um item ainda não é enviado ao SAP.");
    }

    /// <summary>Campo opcional do SAP: vazio ou só espaços vira nulo (nunca string vazia no JSON).</summary>
    internal static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static SapDraftRequest Build(
        SalesInvoice invoice, Branch branch, string? vehicleState, string reference, string? loadCode)
    {
        if (!int.TryParse(branch.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            throw new DefaultException($"A filial {branch.Code} não corresponde a uma filial do SAP.");

        if (branch.SapNfSequenceCode is null)
            throw new DefaultException($"A filial {branch.Code} está sem a sequência de NF do SAP configurada.");

        if (string.IsNullOrWhiteSpace(branch.SapWarehouseCode))
            throw new DefaultException($"A filial {branch.Code} está sem o depósito do SAP configurado.");

        EnsureSingleItem(invoice);
        if (invoice.InvoiceDate is null)
            throw new DefaultException("O documento está sem data.");

        var item = invoice.Items.Single();
        if (item.UsageCode is null || invoice.PaymentConditionCode is null)
            throw new DefaultException("O documento está sem natureza de operação ou condição de pagamento do complemento fiscal.");

        return new SapDraftRequest(
            DocObjectCode: "oInvoices",
            CardCode: invoice.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: invoice.InvoiceDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            SequenceCode: branch.SapNfSequenceCode.Value,
            PaymentGroupCode: invoice.PaymentConditionCode.Value,
            Comments: Comments(reference, invoice.InvoiceNumber, loadCode),
            ClosingRemarks: string.IsNullOrWhiteSpace(invoice.TaxPayerComments) ? null : invoice.TaxPayerComments,
            TaxExtension: new SapDraftTaxExtension(
                Incoterms(invoice.FreightTerms),
                NullIfBlank(invoice.TruckingCompanyCode),
                NullIfBlank(invoice.TruckCode),
                NullIfBlank(vehicleState),
                invoice.NetWeight,
                invoice.GrossWeight),
            DocumentLines:
            [
                new SapDraftLine(item.ItemCode, item.Quantity, item.UnitPrice, branch.SapWarehouseCode, item.UsageCode.Value)
            ]);
    }
}
