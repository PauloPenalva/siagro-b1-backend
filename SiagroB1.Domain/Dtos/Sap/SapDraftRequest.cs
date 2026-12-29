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
/// <param name="DocumentReferences">Notas citadas pelo documento (<c>DocumentReferences</c> da Service Layer). Enviam o complemento
/// de valor, citando a NF original (GAC-1226 parte A), e a remessa de entrega futura na compra, citando a NF mãe (a "Referência
/// NF" da tela, parte B); nulo = omitido do JSON.</param>
/// <param name="DiscountPercent">Desconto do cabeçalho. Só a devolução de compra envia 0 (GAC-1226 fatia 5): baseada numa
/// nota de entrada com retenção, o SAP herda um desconto igual à retenção; nulo = omitido.</param>
/// <param name="ReserveInvoice">"tYES" = nota de entrega futura (<c>OPCH.isIns = 'Y'</c>): só a NF mãe de compra envia
/// (GAC-1226 parte B); nulo = omitido. Nome da propriedade tirado da DI API; a confirmar no SAP de teste.</param>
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
    [property: JsonIgnore] IDictionary<string, object>? UserFields = null,
    decimal? DiscountPercent = null,
    IReadOnlyList<SapDraftDocumentReference>? DocumentReferences = null,
    string? ReserveInvoice = null)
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

/// <summary>
/// Referência a outro documento do SAP (<c>DocumentReferences</c>): <c>RefObjType</c> = "rot_SalesInvoice" e
/// <c>LinkRefTyp</c> = "lrt_00" (valores lidos na Service Layer de teste, nota 309604); <c>RefDocEntr</c> = DocEntry da nota citada.
/// Na compra (remessa de entrega futura) o tipo é "rot_PurchaseInvoice" (conferido na Service Layer de teste, nota 139160).
/// O SAP grava a referência do esboço com <c>LinkRefTyp</c> nulo, mesmo recebendo "lrt_00".
/// </summary>
public record SapDraftDocumentReference(int RefDocEntr, string RefObjType, string LinkRefTyp);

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
    int? BaseLine = null,
    IReadOnlyList<SapDraftWithholdingLine>? WithholdingTaxLines = null,
    string? WTLiable = null)
{
    // Campo (não propriedade) para não mudar a ordem do JSON: a validação roda em toda construção.
    private readonly bool _shapeChecked = CheckShape(ItemCode, UnitPrice, BaseType, BaseEntry, BaseLine);

    /// <summary>Linha que referencia a linha de um documento SAP (ex.: a nota de saída da venda).</summary>
    public static SapDraftLine Based(int baseType, int baseEntry, int baseLine, decimal quantity, string warehouseCode, int usage) =>
        new(null, quantity, null, warehouseCode, usage, baseType, baseEntry, baseLine);

    /// <summary>Linha por item e preço, sem documento base.</summary>
    public static SapDraftLine Priced(string itemCode, decimal quantity, decimal unitPrice, string warehouseCode, int usage) =>
        new(itemCode, quantity, unitPrice, warehouseCode, usage);

    /// <summary>
    /// Linha por item e preço com retenção por linha (contra-nota do produtor, GAC-1226 fatia 4). Sujeita (<paramref name="liable"/>):
    /// os códigos de retenção vão em <c>WithholdingTaxLines</c> (não pode ser vazio) e <c>WTLiable</c> fica de fora; não sujeita
    /// (ex.: remessa sem cobrança): <c>WTLiable</c> = "tNO" e nenhum código.
    /// </summary>
    public static SapDraftLine PricedWithholding(string itemCode, decimal quantity, decimal unitPrice, string warehouseCode,
        int usage, IReadOnlyList<string> wtCodes, bool liable)
    {
        if (!liable)
            return new SapDraftLine(itemCode, quantity, unitPrice, warehouseCode, usage, WTLiable: "tNO");
        if (wtCodes.Count == 0)
            throw new InvalidOperationException("Linha sujeita à retenção sem código de retenção.");
        return new SapDraftLine(itemCode, quantity, unitPrice, warehouseCode, usage,
            WithholdingTaxLines: wtCodes.Select(c => new SapDraftWithholdingLine(c)).ToList());
    }

    /// <summary>
    /// Linha baseada com retenção por linha (devolução de compra, GAC-1226 fatia 5). Mesmas regras de
    /// <see cref="PricedWithholding"/>: não sujeita (<paramref name="liable"/> falso) = <c>WTLiable</c> "tNO" e nenhum código;
    /// sujeita = códigos não vazios em <c>WithholdingTaxLines</c> e <c>WTLiable</c> de fora.
    /// </summary>
    public static SapDraftLine BasedWithholding(int baseType, int baseEntry, int baseLine, decimal quantity, string warehouseCode,
        int usage, IReadOnlyList<string> wtCodes, bool liable)
    {
        if (!liable)
            return new SapDraftLine(null, quantity, null, warehouseCode, usage, baseType, baseEntry, baseLine, WTLiable: "tNO");
        if (wtCodes.Count == 0)
            throw new InvalidOperationException("Linha sujeita à retenção sem código de retenção.");
        return new SapDraftLine(null, quantity, null, warehouseCode, usage, baseType, baseEntry, baseLine,
            wtCodes.Select(c => new SapDraftWithholdingLine(c)).ToList());
    }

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

/// <summary>Código de retenção (<c>OWHT.WTCode</c>) de uma linha do esboço.</summary>
public record SapDraftWithholdingLine(string WTCode);

/// <summary>Documento (esboço ou nota) como a Service Layer devolve, só os campos que o SiagroB1 usa.</summary>
/// <param name="WTAmount">Retenção total do documento (<c>WTAmount</c>); nulo quando a resposta não a traz. Com retenção
/// o <c>DocTotal</c> já vem abatido dela.</param>
/// <param name="TotalDiscount">Desconto do cabeçalho (<c>TotalDiscount</c>); nulo quando a resposta não o traz.</param>
/// <param name="TotalUnknown">O total não veio (OINV.DocTotal nulo, lido por SQL): <paramref name="DocTotal"/> é 0 e não
/// serve para conferir nada.</param>
public record SapDocumentResult(
    int DocEntry,
    int? DocNum,
    decimal DocTotal,
    int? SequenceSerial,
    string? SeriesString,
    IReadOnlyList<SapDocumentLineResult> DocumentLines,
    bool TotalUnknown = false,
    decimal? WTAmount = null,
    decimal? TotalDiscount = null);

/// <summary>Imposto, CFOP e total que o SAP decidiu para a linha.</summary>
/// <param name="LineTotal">Total da linha (<c>LineTotal</c> da Service Layer); nulo quando a resposta não o traz.</param>
public record SapDocumentLineResult(string? TaxCode, string? CFOPCode, decimal? LineTotal = null);
