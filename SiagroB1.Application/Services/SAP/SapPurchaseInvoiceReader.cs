using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services.SAP;

/// <summary>Nota de entrada do SAP (OPCH) no formato que o lançamento da entrada de terceiro consulta.</summary>
/// <param name="CardCode">Fornecedor da nota (a adoção confere com o do documento).</param>
/// <param name="AccessKey">Chave de acesso (OPCH.U_ChaveAcesso), quando a nota tem uma.</param>
/// <param name="DocDate">Data de lançamento da nota (OPCH.DocDate): a contra-nota adotada leva esta data.</param>
public sealed record SapPurchaseInvoiceRef(int DocEntry, int DocNum, string? Canceled, DateTime? UpdateDate,
    decimal? DocTotal, int? DraftKey, int? Serial, string? SeriesStr, string? CardCode = null, string? AccessKey = null,
    decimal? WithheldTotal = null, DateTime? DocDate = null)
{
    /// <summary>Não cancelada. 'Y' é a nota cancelada; 'C' é a linha de estorno, que nunca é "a nota".</summary>
    public bool IsLive => Canceled is null or "N";
}

/// <summary>Cabeçalho da nota de entrada que o fiscal já lançou no SAP, para a adoção (GAC-1226 A2).</summary>
/// <param name="BranchId">Filial da nota (OPCH.BPLId).</param>
/// <param name="AccessKey">Chave de acesso (OPCH.U_ChaveAcesso), quando a nota tem uma.</param>
/// <param name="WithheldTotal">Retenção (OPCH.WTSum): o <paramref name="DocTotal"/> do SAP já vem líquido dela.</param>
/// <param name="IsReserve">Nota de entrega futura (OPCH.isIns = 'Y'): a NF mãe.</param>
public sealed record SapAdoptableNote(int DocEntry, int DocNum, string? Canceled, string? CardCode, int? BranchId,
    int? Serial, string? SeriesStr, decimal? DocTotal, DateTime? DocDate, string? AccessKey,
    decimal? WithheldTotal = null, bool IsReserve = false)
{
    /// <summary>Mesma regra de <see cref="SapPurchaseInvoiceRef.IsLive"/>.</summary>
    public bool IsLive => Canceled is null or "N";
}

/// <summary>Linha da nota a adotar (PCH1). Numérico nulo no SAP vira zero.</summary>
/// <param name="Cfop">CFOP de ENTRADA da linha (PCH1.CFOPCode).</param>
public sealed record SapAdoptableLine(int LineNum, string? ItemCode, string? ItemName, decimal Quantity, decimal Price,
    decimal LineTotal, string? Unit, int? Usage, string? Cfop = null);

/// <summary>Nota de entrada que outra referencia (PCH21, tipo 18): a remessa aponta a NF mãe.</summary>
/// <param name="AccessKeys">Chaves de acesso preenchidas na referência, a da nota referenciada primeiro.</param>
public sealed record SapNoteReference(int LineNum, int? DocEntry, IReadOnlyList<string> AccessKeys);

/// <summary>Retenções lidas da PCH5: códigos (ordem alfabética) e soma de WTAmnt.</summary>
public sealed record SapWithholdingRead(IReadOnlyList<string> Codes, decimal Amount);

/// <summary>Linha da nota de entrada do SAP (PCH1) com o que a adoção confere contra o documento.</summary>
public sealed record SapPurchaseLineAmount(int LineNum, string? ItemCode, decimal? Quantity, decimal? LineTotal);

/// <summary>Base, alíquota e valor de um imposto numa linha da nota do SAP.</summary>
public readonly record struct SapTaxAmount(decimal Base, decimal Rate, decimal Value);

/// <summary>Linha da nota de entrada do SAP (PCH1) com o ICMS, o PIS e o COFINS calculados pelo SAP (PCH4).</summary>
/// <param name="Quantity">PCH1.Quantity: com <paramref name="LineTotal"/>, casa o imposto pelo conteúdo quando a posição não
/// bate (revisão final BE-I3b).</param>
public sealed record SapPurchaseLineTaxes(int LineNum, string? ItemCode, string? TaxCode, string? Cfop,
    string? CstIcms, string? CstPis, string? CstCofins, SapTaxAmount Icms, SapTaxAmount Pis, SapTaxAmount Cofins,
    decimal? Quantity = null, decimal? LineTotal = null);

/// <summary>Linha da nota de entrada de origem (PCH1) por LineNum: a base da devolução de compra (GAC-1226 fatia 5).</summary>
public sealed record SapPurchaseBaseLine(int LineNum, string ItemCode, decimal Quantity, int? Usage);

/// <summary>
/// Leitura da nota de entrada do SAP (OPCH/PCH1/PCH4), da nota de crédito de fornecedor (ORPC/RPC1/RPC4/RPC5) e do cadastro que o lançamento consulta (OUSG, OITM), por SQL no
/// banco da própria empresa (<see cref="SapErpDbContext"/>), sem Service Layer (GAC-1226 fatia 3).
/// </summary>
/// <remarks>
/// As consultas ficam em métodos estáticos para o teste com o provedor SqlServer (<c>ToQueryString</c>): o InMemory
/// aceitaria LINQ que o SQL Server recusa.
/// </remarks>
public class SapPurchaseInvoiceReader(SapErpDbContext sap)
{
    /// <summary>Modelo do documento fiscal no SAP para a NF-e modelo 55.</summary>
    public const string NfeModel = "39";

    /// <summary>Tipo de objeto da nota de entrada (OPCH) no SAP, como a PCH21 o guarda.</summary>
    public const string PurchaseInvoiceObjectType = "18";

    /// <summary>Tamanho do lote de DocEntry por consulta (parâmetros do SQL Server).</summary>
    public const int BatchSize = 1_000;

    /// <summary>
    /// Nota VIVA do fornecedor com o mesmo número, série e modelo "39", por DocEntry. Ignora 'Y' e 'C'. A série é
    /// comparada sem zeros à esquerda dos dois lados (filtra por CardCode + Serial + Model no SQL; a série, em memória).
    /// </summary>
    public virtual async Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindLiveBySupplierNoteAsync(string cardCode, int number,
        string series, CancellationToken ct = default)
    {
        var wanted = NormalizeSeries(series);
        var rows = await SupplierNoteQuery(sap, cardCode, number).ToListAsync(ct);
        return rows.Where(r => NormalizeSeries(r.SeriesStr) == wanted).OrderBy(r => r.DocEntry).ToList();
    }

    /// <summary>A nota pelo DocEntry, viva ou não, ou nulo.</summary>
    public virtual Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default) =>
        FindByDocEntryAsync(SapMarketingDocument.PurchaseInvoice, docEntry, ct);

    /// <summary>
    /// O documento pelo DocEntry na tabela do tipo (OPCH ou ORPC), vivo ou não, ou nulo. Os DocEntry das duas tabelas são
    /// sequências próprias: o mesmo número pode existir em ambas.
    /// </summary>
    public virtual Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(SapMarketingDocument kind, int docEntry,
        CancellationToken ct = default) =>
        (IsCreditNote(kind) ? CreditNoteByDocEntryQuery(sap, docEntry) : ByDocEntryQuery(sap, docEntry)).FirstOrDefaultAsync(ct);

    /// <summary>As notas pelos DocEntry, vivas ou não, em lotes de <see cref="BatchSize"/>. DocEntry inexistente fica de fora.</summary>
    public virtual Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(IReadOnlyCollection<int> docEntries,
        CancellationToken ct = default) =>
        FindByDocEntriesAsync(SapMarketingDocument.PurchaseInvoice, docEntries, ct);

    /// <summary>Como <see cref="FindByDocEntriesAsync(IReadOnlyCollection{int}, CancellationToken)"/>, na tabela do tipo (OPCH ou ORPC).</summary>
    public virtual async Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(SapMarketingDocument kind,
        IReadOnlyCollection<int> docEntries, CancellationToken ct = default)
    {
        var creditNote = IsCreditNote(kind);
        var result = new List<SapPurchaseInvoiceRef>();
        foreach (var batch in docEntries.Distinct().Chunk(BatchSize))
            result.AddRange(await (creditNote ? CreditNotesByDocEntriesQuery(sap, batch) : ByDocEntriesQuery(sap, batch))
                .ToListAsync(ct));
        return result;
    }

    /// <summary>A nota a adotar pelo DocEntry (OPCH), viva ou não, ou nulo.</summary>
    public virtual Task<SapAdoptableNote?> FindAdoptableAsync(int docEntry, CancellationToken ct = default) =>
        AdoptableNoteQuery(sap, docEntry).FirstOrDefaultAsync(ct);

    /// <summary>Linhas da nota a adotar (PCH1), por LineNum.</summary>
    public virtual async Task<IReadOnlyList<SapAdoptableLine>> ReadAdoptableLinesAsync(int docEntry,
        CancellationToken ct = default) =>
        await AdoptableLinesQuery(sap, docEntry).ToListAsync(ct);

    /// <summary>Notas de entrada que a nota referencia (PCH21 do tipo 18), por LineNum. Uma consulta por nota.</summary>
    public virtual async Task<IReadOnlyList<SapNoteReference>> ReadNoteReferencesAsync(int docEntry,
        CancellationToken ct = default) =>
        (await NoteReferencesQuery(sap, docEntry).ToListAsync(ct))
            .Select(r => new SapNoteReference(r.LineNum, r.DocEntry, new[] { r.ReferencedKey, r.AccessKey }
                .Select(NormalizeAccessKey).Where(k => k.Length > 0).Distinct().ToList()))
            .ToList();

    /// <summary>
    /// PCH1 + PCH4 da nota, por LineNum. Imposto classificado pelo nome do tipo (OSTT.Name), comparação exata sem caixa:
    /// "ICMS", "PIS", "COFINS"; os demais (IPI, ST...) ficam de fora. Mais de uma linha do mesmo tipo: soma base e valor,
    /// alíquota da primeira. Linha sem imposto: três zeros.
    /// </summary>
    public virtual Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(int docEntry, CancellationToken ct = default) =>
        ReadLineTaxesAsync(SapMarketingDocument.PurchaseInvoice, docEntry, ct);

    /// <summary>
    /// Como <see cref="ReadLineTaxesAsync(int, CancellationToken)"/>, no documento do tipo (PCH1/PCH4 ou RPC1/RPC4).
    /// </summary>
    public virtual async Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(SapMarketingDocument kind, int docEntry,
        CancellationToken ct = default)
    {
        var creditNote = IsCreditNote(kind);
        var lines = await (creditNote ? CreditNoteLinesQuery(sap, docEntry) : LinesQuery(sap, docEntry)).ToListAsync(ct);
        if (lines.Count == 0)
            return [];

        var taxes = (await (creditNote ? CreditNoteLineTaxesQuery(sap, docEntry) : LineTaxesQuery(sap, docEntry)).ToListAsync(ct))
            .OrderBy(t => t.LineNum).ThenBy(t => t.StaType).ThenBy(t => t.StaCode, StringComparer.Ordinal)
            .ToLookup(t => t.LineNum);

        return lines.OrderBy(l => l.LineNum).Select(l =>
        {
            var lineTaxes = taxes[l.LineNum].ToList();
            return new SapPurchaseLineTaxes(l.LineNum, l.ItemCode, l.TaxCode, l.CfopCode, l.CstCode, l.CstPis, l.CstCofins,
                Sum(lineTaxes, "ICMS"), Sum(lineTaxes, "PIS"), Sum(lineTaxes, "COFINS"), l.Quantity, l.LineTotal);
        }).ToList();
    }

    /// <summary>Utilizações sem cobrança (OUSG.FreeChrgBP = 'Y') entre as pedidas.</summary>
    public virtual async Task<IReadOnlySet<int>> FreeOfChargeUsagesAsync(IReadOnlyCollection<int> usageCodes,
        CancellationToken ct = default)
    {
        if (usageCodes.Count == 0)
            return new HashSet<int>();
        return (await FreeOfChargeUsagesQuery(sap, usageCodes.Distinct().ToList()).ToListAsync(ct)).ToHashSet();
    }

    /// <summary>Unidade de estoque (OITM.InvntryUom) por item; item inexistente não aparece no dicionário.</summary>
    public virtual async Task<IReadOnlyDictionary<string, string?>> InventoryUomsAsync(IReadOnlyCollection<string> itemCodes,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (itemCodes.Count == 0)
            return result;

        foreach (var row in await InventoryUomsQuery(sap, itemCodes.Distinct().ToList()).ToListAsync(ct))
            result[row.ItemCode] = row.InventoryUom;
        return result;
    }

    /// <summary>Grupo do parceiro (OCRD.GroupCode); parceiro inexistente ou sem grupo = nulo.</summary>
    public virtual async Task<short?> PartnerGroupAsync(string cardCode, CancellationToken ct = default) =>
        await PartnerGroupQuery(sap, cardCode).FirstOrDefaultAsync(ct);

    /// <summary>Retenções (PCH5) da nota: códigos em ordem alfabética e soma de WTAmnt. Sem linhas: ([], 0).</summary>
    public virtual Task<SapWithholdingRead> ReadWithholdingAsync(int docEntry, CancellationToken ct = default) =>
        ReadWithholdingAsync(SapMarketingDocument.PurchaseInvoice, docEntry, ct);

    /// <summary>Retenções do documento do tipo: PCH5 (nota de entrada, a "PCH5 da origem") ou RPC5 (nota de crédito).</summary>
    public virtual async Task<SapWithholdingRead> ReadWithholdingAsync(SapMarketingDocument kind, int docEntry,
        CancellationToken ct = default) =>
        ToRead(await (IsCreditNote(kind) ? CreditNoteWithholdingQuery(sap, docEntry) : WithholdingQuery(sap, docEntry))
            .ToListAsync(ct));

    /// <summary>Linhas da nota de entrada de origem (PCH1) por LineNum: a base da devolução (spec §6.3).</summary>
    public virtual async Task<IReadOnlyList<SapPurchaseBaseLine>> ReadBaseLinesAsync(int purchaseDocEntry,
        CancellationToken ct = default) =>
        (await BaseLinesQuery(sap, purchaseDocEntry).ToListAsync(ct)).OrderBy(l => l.LineNum).ToList();

    /// <summary>
    /// Quantidade já devolvida no SAP por linha da nota de origem: RPC1 de ORPC VIVA (CANCELED = 'N') com BaseType 18 e
    /// BaseEntry = a OPCH, somada por BaseLine. As ORPC em <paramref name="excludeCreditNotes"/> (as devoluções do próprio
    /// Siagro, contadas pelo saldo do Siagro) ficam de fora.
    /// </summary>
    public virtual async Task<IReadOnlyDictionary<int, decimal>> ReturnedInSapByBaseLineAsync(int purchaseDocEntry,
        IReadOnlyCollection<int> excludeCreditNotes, CancellationToken ct = default)
    {
        var rows = await ReturnedInSapQuery(sap, purchaseDocEntry, excludeCreditNotes.Distinct().ToList()).ToListAsync(ct);
        return rows.Where(r => r.BaseLine is not null).GroupBy(r => r.BaseLine!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity ?? 0m));
    }

    /// <summary>
    /// Última contra-nota VIVA (CANCELED = 'N') do CardCode numa das sequências: maior DocDate e depois DocEntry; os códigos
    /// da PCH5 dela. Sem contra-nota = nulo; contra-nota sem PCH5 = ([], 0).
    /// </summary>
    public virtual async Task<SapWithholdingRead?> LastCounterNoteWithholdingAsync(string cardCode,
        IReadOnlyCollection<int> sequenceCodes, CancellationToken ct = default)
    {
        if (sequenceCodes.Count == 0)
            return null;

        // OPCH.SeqCode é smallint: a lista vai como short para o EF não emitir CAST([SeqCode] AS int) e perder o índice.
        var shortCodes = sequenceCodes.Where(c => c is >= short.MinValue and <= short.MaxValue)
            .Select(c => (short)c).Distinct().ToList();
        if (shortCodes.Count == 0)
            return null;

        var docEntry = await LastCounterNoteQuery(sap, cardCode, shortCodes).FirstOrDefaultAsync(ct);
        return docEntry is null ? null : await ReadWithholdingAsync(docEntry.Value, ct);
    }

    /// <summary>
    /// Nota VIVA (CANCELED 'N' ou nulo) do fornecedor com a chave de acesso em <c>U_ChaveAcesso</c>, a de menor DocEntry, ou nulo.
    /// A contra-nota leva a chave da NF-e do produtor: achar uma é saber que a entrada já existe no SAP, digitada por fora
    /// do Siagro ou não. <paramref name="exceptDocEntry"/> fica de fora (a nota do próprio documento).
    /// </summary>
    public virtual Task<SapPurchaseInvoiceRef?> LiveByAccessKeyAsync(string cardCode, string accessKey,
        int? exceptDocEntry = null, CancellationToken ct = default) =>
        LiveByAccessKeyQuery(sap, cardCode, accessKey, exceptDocEntry).FirstOrDefaultAsync(ct);

    /// <summary>Todas as notas VIVAS do fornecedor com a chave de acesso: mais de uma é duplicidade no SAP.</summary>
    public virtual async Task<IReadOnlyList<SapPurchaseInvoiceRef>> AllLiveByAccessKeyAsync(string cardCode, string accessKey,
        CancellationToken ct = default) =>
        await LiveByAccessKeyQuery(sap, cardCode, accessKey, null).ToListAsync(ct);

    /// <summary>Códigos ativos (Inactive diferente de 'Y') do OWHT entre os pedidos.</summary>
    public virtual async Task<IReadOnlySet<string>> ActiveWithholdingCodesAsync(IReadOnlyCollection<string> codes,
        CancellationToken ct = default)
    {
        if (codes.Count == 0)
            return new HashSet<string>();
        return (await ActiveWithholdingCodesQuery(sap, codes.Distinct().ToList()).ToListAsync(ct)).ToHashSet();
    }

    // ---------- consultas (estáticas para o teste de tradução) ----------

    internal static IQueryable<SapPurchaseInvoiceRef> SupplierNoteQuery(SapErpDbContext sap, string cardCode, int number) =>
        ToRef(sap.SapPurchaseInvoices.AsNoTracking()
            .Where(i => i.CardCode == cardCode && i.Serial == number && i.Model == NfeModel
                        && (i.Canceled == null || i.Canceled == "N")));

    internal static IQueryable<SapPurchaseInvoiceRef> ByDocEntryQuery(SapErpDbContext sap, int docEntry) =>
        ToRef(sap.SapPurchaseInvoices.AsNoTracking().Where(i => i.DocEntry == docEntry));

    internal static IQueryable<SapPurchaseInvoiceRef> ByDocEntriesQuery(SapErpDbContext sap, IReadOnlyCollection<int> docEntries) =>
        ToRef(sap.SapPurchaseInvoices.AsNoTracking().Where(i => docEntries.Contains(i.DocEntry)));

    internal static IQueryable<SapAdoptableNote> AdoptableNoteQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseInvoices.AsNoTracking()
            .Where(i => i.DocEntry == docEntry)
            .Select(i => new SapAdoptableNote(i.DocEntry, i.DocNum, i.Canceled, i.CardCode, i.BPLId, i.Serial, i.SeriesStr,
                i.DocTotal, i.DocDate, i.AccessKey, i.WithheldTotal, i.IsReserve == "Y"));

    internal static IQueryable<SapAdoptableLine> AdoptableLinesQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseInvoiceLines.AsNoTracking()
            .Where(l => l.DocEntry == docEntry)
            .OrderBy(l => l.LineNum)
            .Select(l => new SapAdoptableLine(l.LineNum, l.ItemCode, l.Description, l.Quantity ?? 0m, l.Price ?? 0m,
                l.LineTotal ?? 0m, l.UnitOfMeasure, l.Usage, l.CfopCode));

    internal sealed record NoteReferenceRow(int LineNum, int? DocEntry, string? ReferencedKey, string? AccessKey);

    internal static IQueryable<NoteReferenceRow> NoteReferencesQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseInvoiceReferences.AsNoTracking()
            .Where(r => r.DocEntry == docEntry && r.RefObjType == PurchaseInvoiceObjectType)
            .OrderBy(r => r.LineNum).ThenBy(r => r.RefType)
            .Select(r => new NoteReferenceRow(r.LineNum, r.RefDocEntr, r.RefAccKey, r.AccessKey));

    /// <summary>Item, quantidade e total de cada linha da nota (PCH1), por LineNum.</summary>
    public virtual Task<IReadOnlyList<SapPurchaseLineAmount>> ReadLineAmountsAsync(int docEntry,
        CancellationToken ct = default) =>
        ReadLineAmountsAsync(SapMarketingDocument.PurchaseInvoice, docEntry, ct);

    /// <summary>Como <see cref="ReadLineAmountsAsync(int, CancellationToken)"/>, no documento do tipo (PCH1 ou RPC1).</summary>
    public virtual async Task<IReadOnlyList<SapPurchaseLineAmount>> ReadLineAmountsAsync(SapMarketingDocument kind, int docEntry,
        CancellationToken ct = default) =>
        (await (IsCreditNote(kind) ? CreditNoteLineAmountsQuery(sap, docEntry) : LineAmountsQuery(sap, docEntry))
            .ToListAsync(ct)).OrderBy(l => l.LineNum).ToList();

    internal static IQueryable<SapPurchaseLineAmount> LineAmountsQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseInvoiceLines.AsNoTracking()
            .Where(l => l.DocEntry == docEntry)
            .Select(l => new SapPurchaseLineAmount(l.LineNum, l.ItemCode, l.Quantity, l.LineTotal));

    internal static IQueryable<LineRow> LinesQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseInvoiceLines.AsNoTracking()
            .Where(l => l.DocEntry == docEntry)
            .Select(l => new LineRow(l.LineNum, l.ItemCode, l.TaxCode, l.CfopCode, l.CstCode, l.CstPis, l.CstCofins,
                l.Quantity, l.LineTotal));

    internal static IQueryable<TaxRow> LineTaxesQuery(SapErpDbContext sap, int docEntry) =>
        from t in sap.SapPurchaseInvoiceLineTaxes.AsNoTracking()
        join type in sap.SapSalesTaxTypes.AsNoTracking() on t.StaType equals type.AbsId
        where t.DocEntry == docEntry
        select new TaxRow(t.LineNum, t.StaType, t.StaCode, type.Name, t.BaseSum, t.TaxRate, t.TaxSum);

    internal static IQueryable<int> FreeOfChargeUsagesQuery(SapErpDbContext sap, IReadOnlyCollection<int> usageCodes) =>
        sap.Usages.AsNoTracking()
            .Where(u => usageCodes.Contains(u.Code) && u.FreeOfChargeBP == "Y")
            .Select(u => u.Code);

    internal static IQueryable<UomRow> InventoryUomsQuery(SapErpDbContext sap, IReadOnlyCollection<string> itemCodes) =>
        sap.Items.AsNoTracking()
            .Where(i => itemCodes.Contains(i.ItemCode))
            .Select(i => new UomRow(i.ItemCode, i.InventoryUom));

    internal static IQueryable<short?> PartnerGroupQuery(SapErpDbContext sap, string cardCode) =>
        sap.BusinessPartners.AsNoTracking().Where(p => p.CardCode == cardCode).Select(p => p.GroupCode);

    internal static IQueryable<WithholdingRow> WithholdingQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseInvoiceWithholdings.AsNoTracking()
            .Where(w => w.AbsEntry == docEntry)
            .Select(w => new WithholdingRow(w.WTCode, w.WTAmnt));

    /// <summary>DocEntry da última contra-nota viva (exclui 'Y' cancelada e 'C' estorno).</summary>
    internal static IQueryable<int?> LastCounterNoteQuery(SapErpDbContext sap, string cardCode,
        IReadOnlyCollection<short> sequenceCodes) =>
        sap.SapPurchaseInvoices.AsNoTracking()
            .Where(i => i.CardCode == cardCode && i.Canceled == "N" && i.SequenceCode != null
                        && sequenceCodes.Contains(i.SequenceCode.Value))
            .OrderByDescending(i => i.DocDate).ThenByDescending(i => i.DocEntry)
            .Select(i => (int?)i.DocEntry);

    internal static IQueryable<SapPurchaseInvoiceRef> LiveByAccessKeyQuery(SapErpDbContext sap, string cardCode,
        string accessKey, int? exceptDocEntry) =>
        ToRef(sap.SapPurchaseInvoices.AsNoTracking()
            .Where(i => i.CardCode == cardCode && (i.Canceled == null || i.Canceled == "N") && i.AccessKey == accessKey
                        && (exceptDocEntry == null || i.DocEntry != exceptDocEntry))
            .OrderBy(i => i.DocEntry));

    internal static IQueryable<string> ActiveWithholdingCodesQuery(SapErpDbContext sap, IReadOnlyCollection<string> codes) =>
        sap.SapWithholdingTaxCodes.AsNoTracking()
            .Where(w => codes.Contains(w.WTCode) && (w.Inactive == null || w.Inactive != "Y"))
            .Select(w => w.WTCode);

    internal static IQueryable<SapPurchaseInvoiceRef> CreditNoteByDocEntryQuery(SapErpDbContext sap, int docEntry) =>
        ToRef(sap.SapPurchaseCreditNotes.AsNoTracking().Where(i => i.DocEntry == docEntry));

    internal static IQueryable<SapPurchaseInvoiceRef> CreditNotesByDocEntriesQuery(SapErpDbContext sap,
        IReadOnlyCollection<int> docEntries) =>
        ToRef(sap.SapPurchaseCreditNotes.AsNoTracking().Where(i => docEntries.Contains(i.DocEntry)));

    internal static IQueryable<SapPurchaseLineAmount> CreditNoteLineAmountsQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseCreditNoteLines.AsNoTracking()
            .Where(l => l.DocEntry == docEntry)
            .Select(l => new SapPurchaseLineAmount(l.LineNum, l.ItemCode, l.Quantity, l.LineTotal));

    internal static IQueryable<LineRow> CreditNoteLinesQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseCreditNoteLines.AsNoTracking()
            .Where(l => l.DocEntry == docEntry)
            .Select(l => new LineRow(l.LineNum, l.ItemCode, l.TaxCode, l.CfopCode, l.CstCode, l.CstPis, l.CstCofins,
                l.Quantity, l.LineTotal));

    internal static IQueryable<TaxRow> CreditNoteLineTaxesQuery(SapErpDbContext sap, int docEntry) =>
        from t in sap.SapPurchaseCreditNoteLineTaxes.AsNoTracking()
        join type in sap.SapSalesTaxTypes.AsNoTracking() on t.StaType equals type.AbsId
        where t.DocEntry == docEntry
        select new TaxRow(t.LineNum, t.StaType, t.StaCode, type.Name, t.BaseSum, t.TaxRate, t.TaxSum);

    internal static IQueryable<WithholdingRow> CreditNoteWithholdingQuery(SapErpDbContext sap, int docEntry) =>
        sap.SapPurchaseCreditNoteWithholdings.AsNoTracking()
            .Where(w => w.AbsEntry == docEntry)
            .Select(w => new WithholdingRow(w.WTCode, w.WTAmnt));

    internal static IQueryable<SapPurchaseBaseLine> BaseLinesQuery(SapErpDbContext sap, int purchaseDocEntry) =>
        sap.SapPurchaseInvoiceLines.AsNoTracking()
            .Where(l => l.DocEntry == purchaseDocEntry && l.ItemCode != null && l.Quantity != null)
            .Select(l => new SapPurchaseBaseLine(l.LineNum, l.ItemCode!, l.Quantity!.Value, l.Usage));

    /// <summary>RPC1 de ORPC viva com base na OPCH (BaseType 18), fora as ORPC excluídas.</summary>
    internal static IQueryable<ReturnedRow> ReturnedInSapQuery(SapErpDbContext sap, int purchaseDocEntry,
        IReadOnlyCollection<int> excludeCreditNotes) =>
        from l in sap.SapPurchaseCreditNoteLines.AsNoTracking()
        join c in sap.SapPurchaseCreditNotes.AsNoTracking() on l.DocEntry equals c.DocEntry
        where c.Canceled == "N" && l.BaseType == 18 && l.BaseEntry == purchaseDocEntry
              && !excludeCreditNotes.Contains(c.DocEntry)
        select new ReturnedRow(l.BaseLine, l.Quantity);

    internal sealed record ReturnedRow(int? BaseLine, decimal? Quantity);

    private static bool IsCreditNote(SapMarketingDocument kind) => kind switch
    {
        SapMarketingDocument.PurchaseInvoice => false,
        SapMarketingDocument.PurchaseCreditNote => true,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    internal sealed record WithholdingRow(string WTCode, decimal? WTAmnt);

    private static SapWithholdingRead ToRead(IReadOnlyList<WithholdingRow> rows) =>
        new(rows.Select(r => r.WTCode.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            rows.Sum(r => r.WTAmnt ?? 0m));

    internal sealed record LineRow(int LineNum, string? ItemCode, string? TaxCode, string? CfopCode, string? CstCode,
        string? CstPis, string? CstCofins, decimal? Quantity, decimal? LineTotal);

    internal sealed record TaxRow(int LineNum, int StaType, string? StaCode, string? TypeName, decimal? BaseSum,
        decimal? TaxRate, decimal? TaxSum);

    internal sealed record UomRow(string ItemCode, string? InventoryUom);

    private static IQueryable<SapPurchaseInvoiceRef> ToRef(IQueryable<SiagroB1.Domain.Entities.SAP.SapPurchaseInvoice> query) =>
        query.Select(i => new SapPurchaseInvoiceRef(i.DocEntry, i.DocNum, i.Canceled, i.UpdateDate, i.DocTotal, i.DraftKey,
            i.Serial, i.SeriesStr, i.CardCode, i.AccessKey, i.WithheldTotal, i.DocDate));

    private static IQueryable<SapPurchaseInvoiceRef> ToRef(IQueryable<SiagroB1.Domain.Entities.SAP.SapPurchaseCreditNote> query) =>
        query.Select(i => new SapPurchaseInvoiceRef(i.DocEntry, i.DocNum, i.Canceled, i.UpdateDate, i.DocTotal, i.DraftKey,
            i.Serial, i.SeriesStr, i.CardCode, i.AccessKey, i.WithheldTotal, i.DocDate));

    private static SapTaxAmount Sum(IReadOnlyList<TaxRow> taxes, string typeName)
    {
        var rows = taxes.Where(t => string.Equals(t.TypeName?.Trim(), typeName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rows.Count == 0)
            return default;
        return new SapTaxAmount(rows.Sum(t => t.BaseSum ?? 0m), rows[0].TaxRate ?? 0m, rows.Sum(t => t.TaxSum ?? 0m));
    }

    /// <summary>Chave de acesso sem espaço nenhum: no SAP ela é digitada, às vezes em grupos de quatro (nula vira vazia).</summary>
    internal static string NormalizeAccessKey(string? accessKey) =>
        string.Concat((accessKey ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));

    /// <summary>Série sem espaços e sem zeros à esquerda ("007" e "7" são a mesma; nula vira vazia).</summary>
    internal static string NormalizeSeries(string? series) => (series ?? "").Trim().TrimStart('0');
}
