using System.ComponentModel.DataAnnotations;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Linha da lista unificada de Documentos de Saída, lida da view <c>SALES_INVOICE_LIST_ROWS</c>:
/// os documentos do Siagro (<c>SALES_INVOICES</c>, <see cref="Origin"/> = "Siagro") somados às NF-e
/// importadas do legado (<c>LEGACY_NFES</c>, <see cref="Origin"/> = "Legacy"). Só leitura.
/// </summary>
/// <remarks>
/// <see cref="Key"/> é a chave da nota de origem — e a FK opcional de <see cref="SalesInvoice"/> e
/// de <see cref="LegacyNfe"/> (só uma das duas existe em cada linha). O status do legado é
/// traduzido na view: autorizada → Confirmed/Authorized; cancelada → Cancelled/Cancelled;
/// inutilizada → Cancelled/Voided. A regra mora na migration que cria a view.
/// </remarks>
public class SalesInvoiceListRow
{
    [Key]
    public Guid Key { get; set; }

    /// <summary>"Siagro" ou "Legacy".</summary>
    public string Origin { get; set; } = string.Empty;

    public string? BranchCode { get; set; }

    public string? InvoiceNumber { get; set; }

    public DateTime? InvoiceDate { get; set; }

    public DateTime SortDate { get; set; }

    public int? RowId { get; set; }

    public InvoiceStatus InvoiceStatus { get; set; }

    public NfeStatus NfeStatus { get; set; }

    public string? CardCode { get; set; }

    public string? CardName { get; set; }

    public string? TaxDocumentNumber { get; set; }

    public string? TaxDocumentSeries { get; set; }

    public string? ChaveNFe { get; set; }

    /// <summary>Total da nota do legado; nas linhas do Siagro é nulo (o total vem de <see cref="SalesInvoice"/>).</summary>
    public decimal? LegacyTotalAmount { get; set; }

    public virtual Branch? Branch { get; set; }

    public virtual SalesInvoice? SalesInvoice { get; set; }

    public virtual LegacyNfe? LegacyNfe { get; set; }
}
