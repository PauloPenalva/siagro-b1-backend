using System.Text.Json.Serialization;

namespace SiagroB1.Domain.Dtos.Sap;

// Nomes das propriedades = nomes do JSON da Service Layer: o objeto vai serializado como está,
// sem política de nomes. Campo opcional nulo é omitido no JSON (nunca string vazia).

/// <summary>
/// Esboço de documento enviado em <c>POST /Drafts</c> (GAC-1226 parte B): nota de saída (<c>oInvoices</c>), nota de
/// crédito (<c>oCreditNotes</c>) ou nota de entrada de terceiro (<c>oPurchaseInvoices</c>, fatia 3). Os opcionais depois de
/// <paramref name="DocumentLines"/> só existem na nota de crédito e na nota de entrada (a nota do fornecedor, como a
/// nota do cliente da devolução externa: <c>SequenceCode = -2</c>, número, série, modelo "39" e <c>U_ChaveAcesso</c>).
/// </summary>
/// <param name="PaymentGroupCode">Só a nota de saída; a de crédito não envia.</param>
/// <param name="TaxExtension">Transporte e pesos: a nota de saída e a nota de crédito BASEADA (com os da devolução);
/// a externa (nota do cliente) não envia.</param>
/// <param name="TaxDate">Data do documento fiscal (a da nota do cliente, na nota de crédito externa).</param>
/// <param name="SequenceSerial">Número da nota do cliente (nota de crédito externa).</param>
/// <param name="SeriesString">Série da nota do cliente (nota de crédito externa).</param>
/// <param name="SequenceModel">Modelo fiscal ("39" na nota do cliente).</param>
/// <param name="UserFields">Campos de usuário que já existem no SAP, achatados no nível do documento. Só chaves
/// começando com <c>U_</c>; o único usado é <c>U_ChaveAcesso</c>. Nunca se cria campo no SAP.</param>
public record SapDraftRequest(
    string DocObjectCode,
    string CardCode,
    int BPL_IDAssignedToInvoice,
    string DocDate,
    int SequenceCode,
    int? PaymentGroupCode,
    string Comments,
    string? ClosingRemarks,
    SapDraftTaxExtension? TaxExtension,
    IReadOnlyList<SapDraftLine> DocumentLines,
    string? TaxDate = null,
    string? DocDueDate = null,
    int? SequenceSerial = null,
    string? SeriesString = null,
    string? SequenceModel = null,
    [property: JsonIgnore] IDictionary<string, object>? UserFields = null)
{
    /// <summary>
    /// <see cref="UserFields"/> como propriedades do próprio documento no JSON (dados de extensão: o nome desta propriedade
    /// não aparece). Tem outro nome porque o System.Text.Json não liga dados de extensão a parâmetro de construtor.
    /// </summary>
    [JsonExtensionData]
    public IDictionary<string, object>? UserFieldProperties { get; } = CheckUserFields(UserFields);

    private static IDictionary<string, object>? CheckUserFields(IDictionary<string, object>? fields)
    {
        if (fields is null) return null;
        foreach (var key in fields.Keys)
        {
            if (key is null || !key.StartsWith("U_", StringComparison.Ordinal) || key.Length == 2)
            {
                throw new ArgumentException($"Campo de usuário inválido: '{key}'. Só chaves iniciadas por U_ são aceitas.", nameof(UserFields));
            }
        }
        return fields;
    }
}

/// <summary>Dados de transporte do esboço (<c>TaxExtension</c> da Service Layer).</summary>
public record SapDraftTaxExtension(
    string Incoterms,
    string? Carrier,
    string? Vehicle,
    string? VehicleState,
    decimal NetWeight,
    decimal GrossWeight);

/// <summary>
/// Linha do esboço: BASEADA (<c>BaseType</c>/<c>BaseEntry</c>/<c>BaseLine</c>, sem <c>ItemCode</c> nem preço) OU por
/// item (<c>ItemCode</c> e <c>UnitPrice</c>, sem base). Qualquer mistura é recusada na construção.
/// </summary>
public record SapDraftLine(
    string? ItemCode,
    decimal Quantity,
    decimal? UnitPrice,
    string WarehouseCode,
    int Usage,
    int? BaseType = null,
    int? BaseEntry = null,
    int? BaseLine = null)
{
    // Campo (não propriedade) para não mudar a ordem do JSON: a validação roda em toda construção.
    private readonly bool _shapeChecked = CheckShape(ItemCode, UnitPrice, BaseType, BaseEntry, BaseLine);

    /// <summary>Linha que referencia a linha de um documento SAP (ex.: a nota de saída da venda).</summary>
    public static SapDraftLine Based(int baseType, int baseEntry, int baseLine, decimal quantity, string warehouseCode, int usage) =>
        new(null, quantity, null, warehouseCode, usage, baseType, baseEntry, baseLine);

    /// <summary>Linha por item e preço, sem documento base.</summary>
    public static SapDraftLine Priced(string itemCode, decimal quantity, decimal unitPrice, string warehouseCode, int usage) =>
        new(itemCode, quantity, unitPrice, warehouseCode, usage);

    private static bool CheckShape(string? itemCode, decimal? unitPrice, int? baseType, int? baseEntry, int? baseLine)
    {
        var anyBase = baseType is not null || baseEntry is not null || baseLine is not null;
        var fullBase = baseType is not null && baseEntry is not null && baseLine is not null;
        var anyItem = !string.IsNullOrWhiteSpace(itemCode) || unitPrice is not null;
        var fullItem = !string.IsNullOrWhiteSpace(itemCode) && unitPrice is not null;

        if (anyBase && anyItem)
            throw new ArgumentException("Linha do esboço: ou baseada em documento, ou por item e preço; não os dois.");
        if (anyBase && !fullBase)
            throw new ArgumentException("Linha do esboço baseada exige BaseType, BaseEntry e BaseLine.");
        if (!anyBase && !fullItem)
            throw new ArgumentException("Linha do esboço por item exige ItemCode e UnitPrice.");
        return true;
    }
}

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

/// <summary>Imposto, CFOP e total que o SAP decidiu para a linha.</summary>
/// <param name="LineTotal">Total da linha (<c>LineTotal</c> da Service Layer); nulo quando a resposta não o traz.</param>
public record SapDocumentLineResult(string? TaxCode, string? CFOPCode, decimal? LineTotal = null);
