namespace SiagroB1.Domain.Dtos.Sap;

// Nomes das propriedades = nomes do JSON da Service Layer: o objeto vai serializado como está,
// sem política de nomes. Campo opcional nulo é omitido no JSON (nunca string vazia).

/// <summary>Esboço de documento enviado em <c>POST /Drafts</c> (GAC-1226 parte B).</summary>
public record SapDraftRequest(
    string DocObjectCode,
    string CardCode,
    int BPL_IDAssignedToInvoice,
    string DocDate,
    int SequenceCode,
    int PaymentGroupCode,
    string Comments,
    string? ClosingRemarks,
    SapDraftTaxExtension TaxExtension,
    IReadOnlyList<SapDraftLine> DocumentLines);

/// <summary>Dados de transporte do esboço (<c>TaxExtension</c> da Service Layer).</summary>
public record SapDraftTaxExtension(
    string Incoterms,
    string? Carrier,
    string? Vehicle,
    string? VehicleState,
    decimal NetWeight,
    decimal GrossWeight);

/// <summary>Linha do esboço.</summary>
public record SapDraftLine(string ItemCode, decimal Quantity, decimal UnitPrice, string WarehouseCode, int Usage);

/// <summary>Documento (esboço ou nota) como a Service Layer devolve, só os campos que o SiagroB1 usa.</summary>
/// <param name="TotalUnknown">O total não veio (OINV.DocTotal nulo, lido por SQL): <paramref name="DocTotal"/> é 0 e não
/// serve para conferir nada.</param>
public record SapDocumentResult(
    int DocEntry,
    int? DocNum,
    decimal DocTotal,
    int? SequenceSerial,
    string? SeriesString,
    IReadOnlyList<SapDocumentLineResult> DocumentLines,
    bool TotalUnknown = false);

/// <summary>Imposto e CFOP que o SAP decidiu para a linha.</summary>
public record SapDocumentLineResult(string? TaxCode, string? CFOPCode);
