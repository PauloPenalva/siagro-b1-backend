using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Leitura de volta, sem estado, do que o SAP calculou na nota de entrada (OPCH/PCH1/PCH4): o imposto de cada linha nas
/// colunas do Siagro e a conferência das linhas da adoção. Usada pelo lançamento (<see cref="SapPurchaseInvoicePostService"/>)
/// e pela sincronização (<see cref="SapPurchaseInvoiceSyncService"/>).
/// </summary>
internal static class SapPurchaseInvoiceReadBack
{
    /// <summary>Tamanho de <see cref="PurchaseInvoiceItem.Cfop"/> (VARCHAR(4)); o teste confere com o modelo do EF.</summary>
    internal const int CfopMaxLength = 4;

    /// <summary>Tamanho de <see cref="PurchaseInvoiceItem.SapTaxCode"/> (VARCHAR(8)).</summary>
    internal const int SapTaxCodeMaxLength = 8;

    /// <summary>Tamanho de <c>CstIcms</c>, <c>CstPis</c> e <c>CstCofins</c> (VARCHAR(3)).</summary>
    internal const int CstMaxLength = 3;

    /// <summary>
    /// Tolerância da quantidade na conferência da adoção (H1): o Siagro guarda 3 casas e o SAP arredonda nas casas da empresa
    /// (2 é comum); uma edição de 0,01 ou mais continua diferente.
    /// </summary>
    internal const decimal QuantityTolerance = 0.005m;

    /// <summary>Maior alíquota que cabe em DECIMAL(7,4) (exclusiva).</summary>
    private const decimal RateLimit = 1_000m;

    /// <summary>Maior base/valor que cabe em DECIMAL(18,2) (exclusivo).</summary>
    private const decimal AmountLimit = 10_000_000_000_000_000m;

    /// <summary>
    /// Linha da nota do SAP que tem linha no documento: a que tem produto. A nota que o fiscal lançou (adoção, GAC-1226 A2)
    /// pode ter linhas sem produto (serviço, texto), que o documento não traz; a que o Siagro lança nunca tem.
    /// </summary>
    internal static bool HasDocumentLine(string? sapItemCode) => !string.IsNullOrWhiteSpace(sapItemCode);

    /// <summary>
    /// O imposto só das linhas que têm linha no documento (<see cref="HasDocumentLine"/>), para <see cref="TryApplyTaxes"/>.
    /// Usado pela adoção e pela releitura da sincronização: as duas têm de casar as mesmas linhas.
    /// </summary>
    internal static IReadOnlyList<SapPurchaseLineTaxes> DocumentLines(IReadOnlyList<SapPurchaseLineTaxes> taxes) =>
        taxes.Where(t => HasDocumentLine(t.ItemCode)).ToList();

    /// <summary>
    /// Linha do SAP casada pela posição (LineNum = posição em <c>Ordered</c>) conferindo o item ou, sem ela, pelo conteúdo
    /// (item, quantidade e total — BE-I3b); sem casar todas, nada é gravado. Texto que não cabe na coluna fica vazio e o
    /// resultado é false (BE-C1). Também a releitura do imposto pela sincronização (<see cref="SapPurchaseInvoiceSyncService"/>).
    /// </summary>
    internal static bool TryApplyTaxes(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        // LineNum repetido nas linhas lidas: não há como casar com segurança — aviso, nunca exceção.
        if (taxes.Select(t => t.LineNum).Distinct().Count() != taxes.Count)
            return false;

        if (taxes.Count != ordered.Count)
            return false;

        // Pela posição (LineNum = posição em Ordered) e, sem ela, pelo conteúdo (BE-I3b): linha removida e recriada no
        // documento muda a ordem, e a adoção já casou as linhas como multiconjunto.
        if ((MatchByPosition(ordered, taxes) ?? MatchByContent(ordered, taxes)) is not { } matched)
            return false;

        // BE-C1: nenhum texto do SAP vira exceção de banco depois de a nota existir. O que não cabe na coluna (ou não se
        // reconhece) fica vazio e o resultado é "não lido por inteiro" — quem chama confirma com o aviso do imposto.
        var complete = true;
        foreach (var (line, sapLine) in matched)
        {
            line.Cfop = Fit(sapLine.Cfop, CfopMaxLength, ref complete);
            line.SapTaxCode = Fit(sapLine.TaxCode, SapTaxCodeMaxLength, ref complete);
            if (IcmsCstOf(sapLine.CstIcms) is { } icms)
            {
                line.CstIcms = icms.Cst;
                if (icms.Origin is { } origin)
                    line.GoodsOrigin = origin;
            }
            else
            {
                line.CstIcms = null;
                complete = false;
            }
            line.CstPis = Fit(sapLine.CstPis, CstMaxLength, ref complete);
            line.CstCofins = Fit(sapLine.CstCofins, CstMaxLength, ref complete);
            (line.IcmsBase, line.IcmsRate, line.IcmsValue) = Fit(sapLine.Icms, ref complete);
            (line.PisBase, line.PisRate, line.PisValue) = Fit(sapLine.Pis, ref complete);
            (line.CofinsBase, line.CofinsRate, line.CofinsValue) = Fit(sapLine.Cofins, ref complete);
        }

        return complete;
    }

    /// <summary>
    /// Linha a linha como multiconjunto (H1), sem depender da ordem: cada linha do documento casa com uma linha do SAP
    /// ainda não usada de mesmo item (aparado, sem caixa), quantidade na <see cref="QuantityTolerance"/> e total da linha na
    /// tolerância do preço em 6 casas do SAP pela quantidade da linha (<see cref="SapAmountTolerance"/>). Mesma quantidade de linhas dos dois lados.
    /// </summary>
    internal static bool SameLines(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineAmount> sapLines)
    {
        if (sapLines.Count != ordered.Count)
            return false;

        var unused = sapLines.ToList();
        foreach (var line in ordered)
        {
            var match = unused.FindIndex(sapLine =>
                string.Equals(sapLine.ItemCode?.Trim(), line.ItemCode?.Trim(), StringComparison.OrdinalIgnoreCase)
                && sapLine.Quantity is { } quantity && Math.Abs(quantity - line.Quantity) <= QuantityTolerance
                && sapLine.LineTotal is { } lineTotal
                && Math.Abs(lineTotal - line.Total) <= SapAmountTolerance.Of(line.Quantity));
            if (match < 0)
                return false;
            unused.RemoveAt(match);
        }

        return true;
    }

    /// <summary>Σ <c>LineTotal</c> do SAP × Σ das linhas do documento (todas, com e sem cobrança), na tolerância da soma das quantidades (<see cref="SapAmountTolerance"/>).</summary>
    internal static bool SameLineSums(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineAmount> sapLines) =>
        Math.Abs(sapLines.Sum(l => l.LineTotal ?? 0m) - ordered.Sum(l => l.Total)) <= SapAmountTolerance.Of(ordered.Select(l => l.Quantity));

    private static bool SameItem(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Linha i do documento ↔ LineNum i do SAP, conferindo o item; nulo se alguma não casa.</summary>
    private static List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>? MatchByPosition(
        IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        var byLine = taxes.ToDictionary(t => t.LineNum);
        var matched = new List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!byLine.TryGetValue(i, out var sapLine) || !SameItem(sapLine.ItemCode, ordered[i].ItemCode))
                return null;
            matched.Add((ordered[i], sapLine));
        }

        return matched;
    }

    /// <summary>
    /// Como a adoção (<see cref="SameLines"/>): cada linha do documento com uma linha do SAP ainda não usada de mesmo item,
    /// quantidade na <see cref="QuantityTolerance"/> e total na tolerância da quantidade da linha (<see cref="SapAmountTolerance"/>); nulo se alguma não casa.
    /// </summary>
    private static List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>? MatchByContent(
        IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes)
    {
        var unused = taxes.ToList();
        var matched = new List<(PurchaseInvoiceItem Line, SapPurchaseLineTaxes Sap)>();
        foreach (var line in ordered)
        {
            var index = unused.FindIndex(t => SameItem(t.ItemCode, line.ItemCode)
                                              && t.Quantity is { } quantity && Math.Abs(quantity - line.Quantity) <= QuantityTolerance
                                              && t.LineTotal is { } total
                                              && Math.Abs(total - line.Total) <= SapAmountTolerance.Of(line.Quantity));
            if (index < 0)
                return null;
            matched.Add((line, unused[index]));
            unused.RemoveAt(index);
        }

        return matched;
    }

    /// <summary>
    /// RR7: base, alíquota e valor do SAP nas colunas do Siagro (DECIMAL(18,2) e DECIMAL(7,4)); o que não cabe fica 0 e
    /// <paramref name="complete"/> = false — nunca uma exceção de banco depois de a nota existir.
    /// </summary>
    private static (decimal Base, decimal Rate, decimal Value) Fit(SapTaxAmount tax, ref bool complete)
    {
        var amountBase = FitNumber(tax.Base, AmountLimit, ref complete);
        var rate = FitNumber(tax.Rate, RateLimit, ref complete);
        var value = FitNumber(tax.Value, AmountLimit, ref complete);
        return (amountBase, rate, value);
    }

    private static decimal FitNumber(decimal value, decimal limit, ref bool complete)
    {
        if (Math.Abs(value) < limit)
            return value;
        complete = false;
        return 0m;
    }

    /// <summary>O texto aparado, se cabe em <paramref name="maxLength"/>; senão nulo e <paramref name="complete"/> = false.</summary>
    private static string? Fit(string? value, int maxLength, ref bool complete)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (trimmed is null || trimmed.Length <= maxLength)
            return trimmed;
        complete = false;
        return null;
    }

    /// <summary>
    /// <c>PCH1.CSTCode</c> no formato do Siagro (BE-C1). O SAP grava "&lt;origem&gt;.&lt;CST&gt;" ("0.51", "0.90"; conferido no
    /// SAP de teste, até 4 caracteres); o Siagro guarda, como o XML do fornecedor e o motor fiscal, o CST (2 dígitos, ou o
    /// CSOSN de 3) em <c>CstIcms</c> e a origem à parte, em <c>GoodsOrigin</c>. Sem ponto, só dígitos que cabem na coluna
    /// valem como estão. Nulo/vazio → (nulo, nulo) — é um valor, não falha. Qualquer outra coisa → nulo (não reconhecido).
    /// </summary>
    internal static (string? Cst, byte? Origin)? IcmsCstOf(string? sapCst)
    {
        if (string.IsNullOrWhiteSpace(sapCst))
            return (null, null);

        var text = sapCst.Trim();
        var dot = text.IndexOf('.');
        if (dot < 0)
            return IsDigits(text) && text.Length is >= 2 and <= CstMaxLength ? (text, null) : null;

        var origin = text[..dot];
        var cst = text[(dot + 1)..];
        if (!IsDigits(cst) || cst.Length is < 2 or > CstMaxLength)
            return null;
        if (origin.Length == 0)
            return (cst, null);
        // Origem da mercadoria: um dígito de 0 a 8 (tabela A do CST).
        return origin.Length == 1 && origin[0] is >= '0' and <= '8' ? (cst, (byte)(origin[0] - '0')) : null;
    }

    private static bool IsDigits(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);
}
