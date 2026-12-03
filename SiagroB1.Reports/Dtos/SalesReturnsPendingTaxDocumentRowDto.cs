namespace SiagroB1.Reports.Dtos;

/// <summary>Uma devolução de venda acompanhada pela nota fiscal (GAC-1226).</summary>
public class SalesReturnsPendingTaxDocumentRowDto
{
    public string InvoiceNumber { get; set; } = "";
    public DateTime InvoiceDate { get; set; }
    public string BranchCode { get; set; } = "";
    public string BranchName { get; set; } = "";
    public string CardCode { get; set; } = "";
    /// <summary>"(código) nome" do snapshot gravado na devolução.</summary>
    public string CardName { get; set; } = "";
    public string OriginInvoiceNumber { get; set; } = "";
    public string OriginTaxDocumentNumber { get; set; } = "";
    public string OriginTaxDocumentSeries { get; set; } = "";
    public string ShipmentLoadCode { get; set; } = "";
    public string ItemSummary { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal TotalValue { get; set; }
    public string Reason { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    /// <summary>Pendente, Em processamento, "Rejeitada: motivo", Emitida ou Informada.</summary>
    public string State { get; set; } = "";
    public DateTime? ResolvedAt { get; set; }
    public int DaysOpen { get; set; }
}
