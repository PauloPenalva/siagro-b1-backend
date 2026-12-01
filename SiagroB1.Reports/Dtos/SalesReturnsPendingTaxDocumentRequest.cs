namespace SiagroB1.Reports.Dtos;

/// <summary>Filtros de "Devoluções com nota pendente" (período = data da devolução).</summary>
public class SalesReturnsPendingTaxDocumentRequest
{
    public DateTime DateFrom { get; set; }
    public DateTime DateTo { get; set; }
    public string? BranchCode { get; set; }
    public string? CardCode { get; set; }

    /// <summary>Inclui também as devoluções cuja nota já foi emitida ou informada.</summary>
    public bool IncludeResolved { get; set; }
}
