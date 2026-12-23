using System.Globalization;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Monta o esboço do complemento de valor no SAP (GAC-1226 parte A, spec §5.1): uma nota de saída (<c>oInvoices</c>) de uma
/// linha, por item e preço, que cita a NF original em <c>DocumentReferences</c>. Função pura: não acessa banco nem rede.
/// A linha leva a natureza que o operador escolheu (o complemento fiscal do contrato não se aplica aqui); sem
/// transporte (<c>Incoterms</c> "9", pesos zero), porque o documento não movimenta nada.
/// </summary>
public static class SapSalesComplementDraftBuilder
{
    /// <summary>Tipo de objeto e de vínculo da referência, lidos na Service Layer de teste (nota 309604).</summary>
    private const string SalesInvoiceObjectType = "rot_SalesInvoice";
    private const string LinkReferenceType = "lrt_00";

    /// <summary>Recusa o que o envio ao SAP não cobre: tipo, uma linha só, natureza e condição, e a NF citada ter nota no SAP.</summary>
    public static void EnsureSupported(SalesInvoice invoice, SalesInvoice origin)
    {
        if (invoice.InvoiceType != SalesInvoiceType.Complement || invoice.TaxDocumentKind != TaxDocumentKind.Nfe)
            throw new DefaultException("Só o complemento de valor do tipo NF-e é enviado ao SAP por este caminho.");

        if (invoice.Items.Count != 1)
            throw new DefaultException("Documento com mais de um item ainda não é enviado ao SAP.");

        if (invoice.Items.Single().UsageCode is null || invoice.PaymentConditionCode is null)
            throw new DefaultException("O documento está sem natureza de operação ou condição de pagamento.");

        if (origin.SapDocEntry is null)
            throw new DefaultException("A NF citada não tem nota no SAP.");
    }

    public static SapDraftRequest Build(SalesInvoice invoice, SalesInvoice origin, Branch branch, string reference, string? loadCode)
    {
        EnsureSupported(invoice, origin);

        if (!int.TryParse(branch.Code, NumberStyles.None, CultureInfo.InvariantCulture, out var branchId))
            throw new DefaultException($"A filial {branch.Code} não corresponde a uma filial do SAP.");

        if (branch.SapNfSequenceCode is null)
            throw new DefaultException($"A filial {branch.Code} está sem a sequência de NF do SAP configurada.");

        if (string.IsNullOrWhiteSpace(branch.SapWarehouseCode))
            throw new DefaultException($"A filial {branch.Code} está sem o depósito do SAP configurado.");

        if (invoice.InvoiceDate is null)
            throw new DefaultException("O documento está sem data.");

        // Quantidade e preço saem como estão: no complemento só de valor a linha já nasce com quantidade 1 e preço = valor.
        var item = invoice.Items.Single();

        return new SapDraftRequest(
            DocObjectCode: "oInvoices",
            CardCode: invoice.CardCode,
            BPL_IDAssignedToInvoice: branchId,
            DocDate: invoice.InvoiceDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            SequenceCode: branch.SapNfSequenceCode.Value,
            PaymentGroupCode: invoice.PaymentConditionCode!.Value,
            Comments: SapSalesInvoiceDraftBuilder.Comments(reference, invoice.InvoiceNumber, loadCode),
            ClosingRemarks: string.IsNullOrWhiteSpace(invoice.TaxPayerComments) ? null : invoice.TaxPayerComments,
            TaxExtension: new SapDraftTaxExtension(SapSalesInvoiceDraftBuilder.Incoterms(FreightTerms.None), null, null, null, 0m, 0m),
            DocumentLines:
            [
                SapDraftLine.Priced(item.ItemCode, item.Quantity, item.UnitPrice, branch.SapWarehouseCode, item.UsageCode!.Value)
            ],
            DocumentReferences:
            [
                new SapDraftDocumentReference(origin.SapDocEntry!.Value, SalesInvoiceObjectType, LinkReferenceType)
            ]);
    }
}
