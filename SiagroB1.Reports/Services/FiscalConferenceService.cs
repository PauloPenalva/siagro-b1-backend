using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Reports.Dtos;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Reports.Services;

/// <summary>
/// Conferência Fiscal do mês (equivale à conferência do SPED Fiscal e do R-2055): lista os
/// documentos escrituráveis item a item. Lê os tributos gravados na linha — nunca recalcula.
/// </summary>
public class FiscalConferenceService(IUnitOfWork db)
{
    public async Task<FiscalConferenceData> BuildAsync(FiscalConferenceRequest request)
    {
        var (included, unauthorized) = await LoadLinesAsync(request);
        var (assessment, totals) = BuildAssessment(included);
        return new FiscalConferenceData
        {
            Documents = included,
            Summary = BuildSummary(included),
            Assessment = assessment,
            AssessmentTotals = totals,
            R2055 = await BuildR2055Async(request),
            Issues = BuildIssues(included, unauthorized),
        };
    }

    /// <summary>
    /// Prévia do R-2055: Funrural retido no mês por produtor. A devolução abate no mês da
    /// DEVOLUÇÃO (prática da EFD-Reinf: o R-2055 do mês anterior já foi enviado), com o Funrural
    /// gravado na própria linha da devolução, atribuído ao produtor da linha de origem.
    /// </summary>
    private async Task<List<R2055ProducerRowDto>> BuildR2055Async(FiscalConferenceRequest request)
    {
        var from = new DateTime(request.Year, request.Month, 1);
        var toExclusive = from.AddMonths(1);
        var branch = string.IsNullOrWhiteSpace(request.BranchCode) ? null : request.BranchCode;

        IQueryable<PurchaseInvoiceItem> Bookable() => BookableInvoiceLines.Purchases(db.Context.PurchaseInvoicesItems
                .AsNoTracking()
                .Include(i => i.PurchaseInvoice))
            .Where(i => i.PurchaseInvoice!.IssueDate >= from && i.PurchaseInvoice.IssueDate < toExclusive)
            .Where(i => branch == null || i.PurchaseInvoice!.BranchCode == branch);

        var origins = await Bookable()
            .Where(i => i.PurchaseInvoice!.InvoiceType != PurchaseInvoiceType.Return)
            .Where(i => i.FunruralInssValue + i.FunruralRatValue + i.FunruralSenarValue > 0)
            .ToListAsync();

        var returns = await Bookable()
            .Where(i => i.PurchaseInvoice!.IsNfeReturn && i.PurchaseInvoiceItemOriginKey != null)
            .Where(i => i.FunruralInssValue + i.FunruralRatValue + i.FunruralSenarValue > 0)
            .ToListAsync();

        // Produtor da linha de origem, em qualquer mês de emissão; a situação da origem não é
        // checada de propósito (a devolução abate no próprio mês, seja qual for a origem).
        var originKeys = returns.Select(r => r.PurchaseInvoiceItemOriginKey).Distinct().ToArray();
        var originProducers = await db.Context.PurchaseInvoicesItems
            .AsNoTracking()
            .Where(i => originKeys.Contains(i.Key))
            .Where(i => i.FunruralInssValue + i.FunruralRatValue + i.FunruralSenarValue > 0)
            .Where(i => i.PurchaseInvoice != null)
            .Select(i => new { i.Key, i.PurchaseInvoice!.CardCode, i.PurchaseInvoice.CardName })
            .ToDictionaryAsync(i => (Guid?)i.Key);

        var lines = origins
            .Select(i => (i.PurchaseInvoice!.CardCode, i.PurchaseInvoice.CardName, Amounts: Amounts(i)))
            .Concat(returns
                .Where(r => originProducers.ContainsKey(r.PurchaseInvoiceItemOriginKey))
                .Select(r =>
                {
                    var o = originProducers[r.PurchaseInvoiceItemOriginKey];
                    return (o.CardCode, o.CardName, Amounts: -Amounts(r));
                }));

        var totals = lines
            .GroupBy(l => l.CardCode)
            .Select(g => (CardCode: g.Key,
                Name: string.IsNullOrWhiteSpace(g.First().CardName) ? g.Key : g.First().CardName!,
                Amounts: new FunruralAmounts(g.Sum(l => l.Amounts.Base), g.Sum(l => l.Amounts.InssValue), g.Sum(l => l.Amounts.RatValue), g.Sum(l => l.Amounts.SenarValue))))
            .ToList();

        var codes = totals.Select(t => t.CardCode).ToArray();
        var partners = await db.Context.BusinessPartners
            .AsNoTracking()
            .Where(p => codes.Contains(p.CardCode))
            .ToDictionaryAsync(p => p.CardCode);

        return totals
            .Select(t =>
            {
                partners.TryGetValue(t.CardCode, out var partner);
                return new R2055ProducerRowDto
                {
                    CardCode = t.CardCode,
                    CardName = partner?.CardName ?? t.Name,
                    TaxId = !string.IsNullOrWhiteSpace(partner?.RuralProducerCpf) ? partner!.RuralProducerCpf! : partner?.TaxId ?? "",
                    ProducerType = ProducerTypeText(partner?.RuralProducerType),
                    Base = t.Amounts.Base,
                    Inss = t.Amounts.InssValue,
                    Rat = t.Amounts.RatValue,
                    Senar = t.Amounts.SenarValue,
                    Total = t.Amounts.Total,
                };
            })
            .OrderBy(r => r.CardName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.CardCode, StringComparer.Ordinal)
            .ToList();
    }

    private static FunruralAmounts Amounts(PurchaseInvoiceItem i) =>
        new(i.FunruralBase, i.FunruralInssValue, i.FunruralRatValue, i.FunruralSenarValue);

    private static string ProducerTypeText(RuralProducerType? type) => type switch
    {
        RuralProducerType.Individual => "Pessoa física",
        RuralProducerType.SpecialInsured => "Segurado especial",
        RuralProducerType.LegalEntity => "Pessoa jurídica",
        _ => "",
    };

    private const string RuleNoCfop = "Item sem CFOP";
    private const string RuleNoCst = "Item sem CST de ICMS";
    private const string RuleIncomingCfopInOutgoing = "CFOP de entrada em documento de saída";
    private const string RuleOutgoingCfopInIncoming = "CFOP de saída em documento de entrada";
    private const string RuleIcmsMismatch = "ICMS difere de base × alíquota";
    private const string RuleNoAccessKey = "NF-e sem chave de acesso válida";
    private const string RuleNotAuthorized = "NF-e própria confirmada e não autorizada";

    /// <summary>Diferença tolerada entre o ICMS gravado e base × alíquota (arredondamento).</summary>
    private const decimal IcmsTolerance = 0.01m;

    /// <summary>
    /// Regras 1-5 sobre as linhas incluídas; regra 6 uma vez por documento de NF-e própria não
    /// autorizada (não por item). Ordem: data, número, item.
    /// </summary>
    private static List<FiscalIssueDto> BuildIssues(
        List<FiscalDocumentLineDto> included, List<FiscalDocumentLineDto> unauthorized)
    {
        var issues = new List<FiscalIssueDto>();

        foreach (var line in included)
        {
            if (string.IsNullOrWhiteSpace(line.Cfop))
                issues.Add(Issue(line, RuleNoCfop));

            if (string.IsNullOrWhiteSpace(line.CstIcms))
                issues.Add(Issue(line, RuleNoCst));

            // Devolução usa CFOP de direção oposta ao documento; não é erro.
            if (!line.IsReturn)
            {
                if (line.DocumentType == "Saída" && line.Direction == "E")
                    issues.Add(Issue(line, RuleIncomingCfopInOutgoing));
                else if (line.DocumentType == "Entrada" && line.Direction == "S")
                    issues.Add(Issue(line, RuleOutgoingCfopInIncoming));
            }

            if (Math.Abs(Math.Round(line.IcmsBase * line.IcmsRate / 100m, 2) - line.IcmsDeferredValue - line.IcmsValue) > IcmsTolerance)
                issues.Add(Issue(line, RuleIcmsMismatch));

            if (line.Model == "55" && !IsValidAccessKey(line.AccessKey))
                issues.Add(Issue(line, RuleNoAccessKey));
        }

        foreach (var document in unauthorized.GroupBy(l => l.DocumentKey))
            issues.Add(Issue(document.First(), RuleNotAuthorized, forDocument: true));

        return issues
            .OrderBy(i => i.Date)
            .ThenBy(i => i.Number, StringComparer.Ordinal)
            .ThenBy(i => i.ItemCode, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsValidAccessKey(string? key) =>
        key is { Length: 44 } && key.All(char.IsAsciiDigit);

    private static FiscalIssueDto Issue(FiscalDocumentLineDto line, string rule, bool forDocument = false) => new()
    {
        Direction = line.Direction,
        Date = line.Date,
        Number = line.Number,
        InternalNumber = line.InternalNumber,
        Partner = line.Partner,
        ItemCode = forDocument ? null : line.ItemCode,
        Rule = rule,
        DocumentKey = line.DocumentKey,
    };

    /// <summary>Agrupa por direção, CST, CFOP e alíquota; "E" vem antes de "S".</summary>
    private static List<FiscalSummaryRowDto> BuildSummary(List<FiscalDocumentLineDto> lines) => lines
        .GroupBy(l => (l.Direction, l.CstIcms, l.Cfop, l.IcmsRate))
        .Select(g => new FiscalSummaryRowDto
        {
            Direction = g.Key.Direction,
            CstIcms = g.Key.CstIcms,
            Cfop = g.Key.Cfop,
            IcmsRate = g.Key.IcmsRate,
            OperationValue = g.Sum(l => l.OperationValue),
            IcmsBase = g.Sum(l => l.IcmsBase),
            IcmsValue = g.Sum(l => l.IcmsValue),
        })
        .OrderBy(r => r.Direction, StringComparer.Ordinal)
        .ThenBy(r => r.Cfop, StringComparer.Ordinal)
        .ThenBy(r => r.CstIcms, StringComparer.Ordinal)
        .ThenBy(r => r.IcmsRate)
        .ToList();

    /// <summary>Saída (CFOP 5/6/7) debita o ICMS; entrada (1/2/3) credita. A direção já vem do CFOP.</summary>
    private static (List<IcmsAssessmentRowDto> Rows, IcmsAssessmentTotalsDto Totals) BuildAssessment(
        List<FiscalDocumentLineDto> lines)
    {
        var rows = lines
            .GroupBy(l => l.Cfop)
            .Select(g => new IcmsAssessmentRowDto
            {
                Cfop = g.Key,
                OperationValue = g.Sum(l => l.OperationValue),
                Debit = g.Where(l => l.Direction == "S").Sum(l => l.IcmsValue),
                Credit = g.Where(l => l.Direction == "E").Sum(l => l.IcmsValue),
            })
            .OrderBy(r => r.Cfop, StringComparer.Ordinal)
            .ToList();

        var debits = rows.Sum(r => r.Debit);
        var credits = rows.Sum(r => r.Credit);
        return (rows, new IcmsAssessmentTotalsDto { Debits = debits, Credits = credits, Balance = debits - credits });
    }

    /// <summary>
    /// Linhas escrituráveis do mês e, à parte, as de NF-e PRÓPRIA ainda não autorizada (ficam fora
    /// dos totais e viram inconsistência). Entrada de terceiro não depende da autorização.
    /// </summary>
    public async Task<(List<FiscalDocumentLineDto> Included, List<FiscalDocumentLineDto> Unauthorized)> LoadLinesAsync(
        FiscalConferenceRequest request)
    {
        var from = new DateTime(request.Year, request.Month, 1);
        var toExclusive = from.AddMonths(1);
        var branch = string.IsNullOrWhiteSpace(request.BranchCode) ? null : request.BranchCode;

        // Período pela data fiscal: a devolução marcada para nota conta no mês da nota, não no da confirmação.
        IQueryable<SalesInvoiceItem> SalesOfPeriod() => SalesInvoiceFiscalDate.Between(db.Context.SalesInvoicesItems
                .AsNoTracking()
                .Include(i => i.SalesInvoice)
                .Where(i => i.SalesInvoice != null), from, toExclusive)
            .Where(i => branch == null || i.SalesInvoice!.BranchCode == branch);

        IQueryable<PurchaseInvoiceItem> PurchasesOfPeriod() => db.Context.PurchaseInvoicesItems
            .AsNoTracking()
            .Include(i => i.PurchaseInvoice)
            .Where(i => i.PurchaseInvoice != null)
            .Where(i => (i.PurchaseInvoice!.PostingDate ?? i.PurchaseInvoice.IssueDate) >= from
                     && (i.PurchaseInvoice.PostingDate ?? i.PurchaseInvoice.IssueDate) < toExclusive)
            .Where(i => branch == null || i.PurchaseInvoice!.BranchCode == branch);

        var included = new List<FiscalDocumentLineDto>();
        var unauthorized = new List<FiscalDocumentLineDto>();

        foreach (var item in await BookableInvoiceLines.Sales(SalesOfPeriod()).ToListAsync())
            included.Add(SaleLine(item, item.SalesInvoice!));
        foreach (var item in await BookableInvoiceLines.UnauthorizedOwnSales(SalesOfPeriod()).ToListAsync())
            unauthorized.Add(SaleLine(item, item.SalesInvoice!));

        foreach (var item in await BookableInvoiceLines.BookedPurchases(PurchasesOfPeriod(), db.Context.PurchaseInvoices).ToListAsync())
            included.Add(PurchaseLine(item, item.PurchaseInvoice!));
        foreach (var item in await BookableInvoiceLines.UnauthorizedOwnPurchases(PurchasesOfPeriod()).ToListAsync())
            unauthorized.Add(PurchaseLine(item, item.PurchaseInvoice!));

        return (Sort(included), Sort(unauthorized));
    }

    private static List<FiscalDocumentLineDto> Sort(List<FiscalDocumentLineDto> lines) => lines
        .OrderBy(l => l.Date)
        .ThenBy(l => l.DocumentType, StringComparer.Ordinal)
        .ThenBy(l => l.Number, StringComparer.Ordinal)
        .ThenBy(l => l.ItemCode, StringComparer.Ordinal)
        .ToList();

    /// <summary>
    /// Linha de saída. A devolução com a nota do CLIENTE informada (GAC-1226, spec 2026-11-30 §6.6) é emissão de
    /// terceiros (IND_EMIT 1): chave, número e série informados (já gravados nos campos da NF-e), data de emissão
    /// informada e os valores que o Siagro calculou para a devolução.
    /// </summary>
    private static FiscalDocumentLineDto SaleLine(SalesInvoiceItem item, SalesInvoice invoice)
    {
        var informed = invoice.IsNfeReturn && invoice.TaxDocumentIssuedByThirdParty;
        var date = SalesInvoiceFiscalDate.Of(invoice) ?? invoice.InvoiceDate;
        return new FiscalDocumentLineDto
        {
            Direction = DirectionOf(item.Cfop, "S"),
            Date = date ?? default,
            Model = informed ? "55" : ModelOf(invoice.TaxDocumentKind),
            Series = invoice.TaxDocumentSeries ?? "",
            Number = invoice.TaxDocumentNumber ?? invoice.InvoiceNumber ?? "",
            InternalNumber = invoice.InvoiceNumber ?? "",
            AccessKey = invoice.ChaveNFe,
            Partner = Partner(invoice.CardCode, invoice.CardName),
            ItemCode = item.ItemCode,
            ItemName = item.ItemName ?? "",
            Cfop = item.Cfop ?? "",
            CstIcms = item.CstIcms ?? "",
            OperationValue = item.GrandTotal,
            IcmsBase = item.IcmsBase,
            IcmsRate = item.IcmsRate,
            IcmsValue = item.IcmsValue,
            UsageCode = item.UsageCode,
            CstPis = item.CstPis ?? "",
            PisValue = item.PisValue,
            CstCofins = item.CstCofins ?? "",
            CofinsValue = item.CofinsValue,
            DocumentType = "Saída",
            DocumentKey = invoice.Key,
            IsReturn = invoice.InvoiceType == SalesInvoiceType.Return,
            IcmsDeferredValue = item.IcmsDeferredValue,
            IssuerType = informed ? "1" : "0",
            CardCode = invoice.CardCode,
            IssueDate = date,
            Quantity = item.Quantity,
            UnitOfMeasureCode = item.UnitOfMeasureCode ?? "",
            UnitPrice = item.UnitPrice,
            DiscountValue = item.DiscountValue,
            FreightValue = item.FreightValue,
            InsuranceValue = item.InsuranceValue,
            OtherExpensesValue = item.OtherExpensesValue,
            PisBase = item.PisBase,
            PisRate = item.PisRate,
            CofinsBase = item.CofinsBase,
            CofinsRate = item.CofinsRate,
            NfeItemNumber = item.NfeItemNumber,
            FreightTerms = invoice.FreightTerms,
            IsComplement = item.ComplementedItemKey != null || invoice.InvoiceType == SalesInvoiceType.IcmsComplement,
        };
    }

    private static FiscalDocumentLineDto PurchaseLine(PurchaseInvoiceItem item, PurchaseInvoice invoice) => new()
    {
        Direction = DirectionOf(item.Cfop, "E"),
        Date = invoice.PostingDate ?? invoice.IssueDate ?? default,
        Model = ModelOf(invoice.TaxDocumentKind),
        Series = invoice.TaxDocumentSeries ?? "",
        Number = invoice.TaxDocumentNumber ?? invoice.InvoiceNumber ?? "",
        InternalNumber = invoice.InvoiceNumber ?? "",
        AccessKey = invoice.ChaveNFe,
        Partner = Partner(invoice.CardCode, invoice.CardName),
        ItemCode = item.ItemCode ?? "",
        ItemName = item.ItemName ?? "",
        Cfop = item.Cfop ?? "",
        CstIcms = item.CstIcms ?? "",
        OperationValue = item.GrandTotal,
        IcmsBase = item.IcmsBase,
        IcmsRate = item.IcmsRate,
        IcmsValue = item.IcmsValue,
        UsageCode = item.UsageCode,
        CstPis = item.CstPis ?? "",
        PisValue = item.PisValue,
        CstCofins = item.CstCofins ?? "",
        CofinsValue = item.CofinsValue,
        DocumentType = "Entrada",
        DocumentKey = invoice.Key,
        IsReturn = invoice.InvoiceType == PurchaseInvoiceType.Return,
        IcmsDeferredValue = item.IcmsDeferredValue,
        IssuerType = invoice.IssuerType == DocumentIssuerType.Own ? "0" : "1",
        CardCode = invoice.CardCode,
        IssueDate = invoice.IssueDate,
        Quantity = item.Quantity,
        UnitOfMeasureCode = item.UnitOfMeasureCode ?? "",
        UnitPrice = item.UnitPrice,
        DiscountValue = item.DiscountValue,
        FreightValue = item.FreightValue,
        InsuranceValue = item.InsuranceValue,
        OtherExpensesValue = item.OtherExpensesValue,
        PisBase = item.PisBase,
        PisRate = item.PisRate,
        CofinsBase = item.CofinsBase,
        CofinsRate = item.CofinsRate,
        NfeItemNumber = item.NfeItemNumber,
        FreightTerms = invoice.FreightTerms,
        IsComplement = item.ComplementedItemKey != null
            || invoice.InvoiceType is PurchaseInvoiceType.ValueComplement or PurchaseInvoiceType.IcmsComplement,
    };

    /// <summary>1/2/3 = entrada, 5/6/7 = saída; sem CFOP vale a direção do documento.</summary>
    private static string DirectionOf(string? cfop, string documentDirection) => cfop?.Trim() switch
    {
        [var first, ..] when first is '1' or '2' or '3' => "E",
        [var first, ..] when first is '5' or '6' or '7' => "S",
        _ => documentDirection,
    };

    private static string ModelOf(TaxDocumentKind kind) => kind == TaxDocumentKind.Nfe ? "55" : "01";

    private static string Partner(string code, string? name) => string.IsNullOrWhiteSpace(name) ? code : $"({code}) {name}";
}
