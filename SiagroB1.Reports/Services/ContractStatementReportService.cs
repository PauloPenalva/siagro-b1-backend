using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Queries;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Helpers;

namespace SiagroB1.Reports.Services;

/// <summary>
/// Extrato do Contrato (compra ou venda), para conferir e fechar o contrato nos três lados:
/// físico (alocações e washout), fiscal (itens de nota vinculados), financeiro (títulos e baixas).
/// Fecha com um quadro de saldos e as diferenças entre os lados. É o equivalente ao AGRR062A do
/// Protheus. Spec: docs/superpowers/specs/2026-10-21-contract-statement-report-design.md.
/// Os números físicos vêm de <see cref="ContractPositionData"/>, os mesmos da Posição de Contratos.
/// </summary>
public class ContractStatementReportService(IUnitOfWork db, IFastReportService reportService, IConfiguration configuration)
{
    public const string TemplateName = "ContractStatement.frx";
    public const string DataSourceName = "Rows";

    public const int PhysicalSection = 1;
    public const int FiscalSection = 2;
    public const int TitlesSection = 3;
    public const int SettlementsSection = 4;
    public const int FixationsSection = 5;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public async Task<byte[]> ExecuteAsync(ContractStatementSide side, Guid key)
    {
        var data = side == ContractStatementSide.Purchase
            ? await PurchaseAsync(key)
            : await SalesAsync(key);

        // Em SAPB1 o Siagro não calcula tributos: a coluna ICMS sai em branco.
        if (!IsStandalone())
        {
            foreach (var row in data.Rows.Where(r => r.Section == FiscalSection))
                (row.A2, row.HA2) = (0m, "");
        }

        var parameters = new Dictionary<string, object>
        {
            ["pTitle"] = side == ContractStatementSide.Purchase
                ? "EXTRATO DO CONTRATO DE COMPRA"
                : "EXTRATO DO CONTRATO DE VENDA",
            ["pHeader"] = data.Header,
            ["pSummary"] = data.Summary,
            ["pRowCount"] = data.Rows.Count,
            [FastReportService.StandaloneParameter] = IsStandalone(),
        };

        return await reportService.GeneratePdfAsync(TemplateName, data.Rows, DataSourceName, DataSourceName, parameters);
    }

    private bool IsStandalone() =>
        !string.Equals(configuration.GetValue<string>("Erp"), "SAPB1", StringComparison.OrdinalIgnoreCase);

    public sealed record StatementData(List<ContractStatementRowDto> Rows, string Header, string Summary);

    // ------------------------------------------------------------------ compra

    public async Task<StatementData> PurchaseAsync(Guid key)
    {
        var context = db.Context;
        var contract = await context.PurchaseContracts.AsNoTracking()
                           .FirstOrDefaultAsync(c => c.Key == key)
                       ?? throw new NotFoundException("Contrato de compra não encontrado.");

        var position = (await ContractPositionData.PurchasePositionsAsync(
            context, context.PurchaseContracts.Where(c => c.Key == key))).Single();

        var rows = new List<ContractStatementRowDto>();

        // Físico: uma linha por alocação.
        var allocations = await context.PurchaseContractsAllocations.AsNoTracking()
            .Where(a => a.PurchaseContractKey == key)
            .Select(a => new
            {
                a.Volume,
                T = a.StorageTransaction,
            })
            .ToListAsync();

        foreach (var a in allocations.OrderBy(a => a.T?.TransactionDate).ThenBy(a => a.T?.Code, StringComparer.Ordinal))
        {
            var t = a.T;
            rows.Add(PurchasePhysical(new ContractStatementRowDto
            {
                Date = Day(t?.TransactionDate),
                Document = t?.Code ?? "",
                Movement = t is null ? "" : PurchaseMovement(t.TransactionType),
                Detail1 = t?.TruckCode ?? "",
                Detail2 = InvoiceRef(t?.InvoiceNumber, t?.InvoiceSerie),
                Q1 = t?.GrossWeight ?? 0m,
                Q2 = t is null ? 0m : t.DryingDiscount + t.CleaningDiscount + t.OthersDicount,
                Q3 = t?.NetWeight ?? 0m,
                Q4 = a.Volume,
            }));
        }

        var washouts = await context.PurchaseContractsWashouts.AsNoTracking()
            .Where(w => w.PurchaseContractKey == key
                        && (w.Status == PurchaseContractWashoutStatus.InApproval
                            || w.Status == PurchaseContractWashoutStatus.Approved))
            .OrderBy(w => w.Sequence)
            .ToListAsync();
        foreach (var w in washouts)
            rows.Add(PurchasePhysical(WashoutRow(w.Sequence, w.CreatedAt, w.Status.ToString(), w.FixedVolume + w.UnfixedVolume)));

        rows.AddRange(await PurchaseFiscalRowsAsync(key));

        var fixations = await context.PurchaseContractsPriceFixations.AsNoTracking()
            .Where(f => f.PurchaseContractKey == key && f.Status == PriceFixationStatus.Confirmed)
            .Select(f => new FixationLine(f.FixationDate, f.FinancialDueDate, f.FixationVolume, f.FixationPrice))
            .ToListAsync();

        var financial = await FinancialAsync(rows,
            context.FinancialDocuments.Where(d => d.PurchaseContractKey == key), FinancialDirection.Payable);

        if (contract.Type == ContractType.ToBeDetermined)
            AddFixations(rows, fixations);

        var header = Header(
            contract.Code, contract.Type, contract.Status, contract.CardCode, contract.CardName,
            contract.ItemCode, contract.ItemName, await HarvestNameAsync(contract.HarvestSeasonCode),
            contract.UnitOfMeasureCode, contract.DeliveryStartDate, contract.DeliveryEndDate,
            contract.TotalVolume, contract.StandardPrice, contract.StandardCurrency, FreightText(contract.FreightTerms),
            contract.StandardCashFlowDate, contract.PaymentTerms);

        var contractValue = ContractValue(contract.Type, contract.TotalVolume, contract.StandardPrice, fixations);
        var summary = Summary(ContractStatementSide.Purchase, position, contract.UnitOfMeasureCode, contractValue, rows, financial);
        return new StatementData(Order(rows), header, summary);
    }

    /// <summary>
    /// Fiscal da compra: cada quantidade faturada conta uma vez. O contrato que vale é o do vínculo de cobertura Active
    /// (GAC-1226, 2026-12-24 §7.2): a linha sem este contrato entra pela parte vinculada a ele, e a linha com este contrato
    /// entra inteira, menos o que está vinculado a outros. A NF mãe de entrega futura só tem o vínculo, nunca o contrato na
    /// linha. A NF do produtor e a contranota dela são a mesma compra em dois documentos: conta a contranota confirmada; sem
    /// ela, a do produtor. Decide pelo dado, sem ler a configuração: só há vínculo onde a cobertura de compra foi ligada.
    /// </summary>
    private async Task<IEnumerable<ContractStatementRowDto>> PurchaseFiscalRowsAsync(Guid key)
    {
        var context = db.Context;
        var active = context.FiscalCoverageLinks.AsNoTracking()
            .Where(l => l.Side == FiscalCoverageSide.Purchase && l.Status == FiscalCoverageStatus.Active
                        && (l.Kind == FiscalCoverageKind.Invoice || l.Kind == FiscalCoverageKind.FutureDeliveryInvoice));

        var items = context.PurchaseInvoicesItems.AsNoTracking();

        var own = await PurchaseFiscalLinesAsync(items.Where(i =>
            i.PurchaseContractKey == key
            // A linha do produtor sai quando a contranota confirmada dela também tem contrato.
            && !items.Any(n => n.ProducerInvoiceItemKey == i.Key && n.PurchaseContractKey != null
                               && n.PurchaseInvoice!.InvoiceStatus == InvoiceStatus.Confirmed)
            // A contranota não confirmada sai enquanto a linha do produtor conta.
            && (i.ProducerInvoiceItemKey == null || i.PurchaseInvoice!.InvoiceStatus == InvoiceStatus.Confirmed
                || !items.Any(p => p.Key == i.ProducerInvoiceItemKey && p.PurchaseContractKey != null
                                   && p.PurchaseInvoice!.InvoiceStatus != InvoiceStatus.Cancelled))));
        var elsewhere = own.Count == 0
            ? []
            : await LinkedAsync(active.Where(l => l.PurchaseInvoiceItem!.PurchaseContractKey == key && l.PurchaseContractKey != key));

        // Contranota sem contrato na linha: ela conta pela parte vinculada, que sai da linha do produtor.
        var inCounterNote = own.Count == 0
            ? []
            : await active
                .Where(l => l.PurchaseInvoiceItem!.PurchaseContractKey == null
                            && l.PurchaseInvoiceItem.PurchaseInvoice!.InvoiceStatus != InvoiceStatus.Cancelled
                            && items.Any(p => p.Key == l.PurchaseInvoiceItem.ProducerInvoiceItemKey && p.PurchaseContractKey == key))
                .GroupBy(l => l.PurchaseInvoiceItem!.ProducerInvoiceItemKey!.Value)
                .Select(g => new { g.Key, Kg = g.Sum(l => l.Quantity), Amount = g.Sum(l => l.Amount) })
                .ToDictionaryAsync(g => g.Key, g => new Linked(g.Kg, g.Amount));

        var linked = await LinkedAsync(active.Where(l =>
            l.PurchaseContractKey == key
            && (l.PurchaseInvoiceItem!.PurchaseContractKey == null || l.PurchaseInvoiceItem.PurchaseContractKey != key)));
        var linkedKeys = linked.Keys.ToList();
        var covered = linkedKeys.Count == 0
            ? []
            : await PurchaseFiscalLinesAsync(context.PurchaseInvoicesItems.Where(i => linkedKeys.Contains(i.Key!.Value)));

        return own.Select(i => elsewhere.TryGetValue(i.Key, out var other) ? i.Without(other) : i)
            .Select(i => i is not null && inCounterNote.TryGetValue(i.Key, out var counted) ? i.Without(counted) : i)
            .OfType<PurchaseFiscalLine>()
            .Concat(covered.Select(i => i.Only(linked[i.Key])))
            .OrderBy(i => i.IssueDate).ThenBy(i => i.TaxDocumentNumber, StringComparer.Ordinal)
            .Select(PurchaseFiscalRow);
    }

    private sealed record Linked(decimal Kg, decimal Amount);

    private sealed record PurchaseFiscalLine(
        Guid Key, decimal Quantity, decimal UnitPrice, decimal ComplementAmount, decimal IcmsValue, string? UnitOfMeasureCode,
        string? Cfop, string? UsageName, PurchaseInvoiceType InvoiceType, InvoiceStatus InvoiceStatus, DateTime? IssueDate,
        string? TaxDocumentNumber, string? TaxDocumentSeries, string? InvoiceNumber, PurchaseFutureDeliveryRole FutureDeliveryRole)
    {
        /// <summary>Quantidade × preço; no vínculo e no resto da linha, o R$ do vínculo, que fecha com o título.</summary>
        public decimal Amount { get; init; } = Round2(Quantity * UnitPrice);

        /// <summary>Só a parte vinculada, na unidade da linha.</summary>
        public PurchaseFiscalLine Only(Linked part) => this with
        {
            Quantity = IsKg ? part.Kg : InLineUnit(part.Amount),
            Amount = part.Amount,
            // Só existe vínculo em SAPB1, onde a coluna ICMS sai em branco: não há o que ratear.
            IcmsValue = 0m,
        };

        /// <summary>
        /// A linha sem a parte vinculada a outros contratos, na unidade dela; nula quando não sobra nada.
        /// </summary>
        public PurchaseFiscalLine? Without(Linked other)
        {
            var amount = Amount - other.Amount;
            var quantity = IsKg ? Quantity - other.Kg : InLineUnit(amount);
            return quantity <= 0m ? null : this with { Quantity = quantity, Amount = amount };
        }

        /// <summary>O vínculo é em kg: em outra unidade a quantidade sai na proporção do R$, que o vínculo sempre respeita.</summary>
        private decimal InLineUnit(decimal amount) =>
            Amount == 0m ? 0m : decimal.Round(Quantity * amount / Amount, 3, MidpointRounding.ToEven);

        private bool IsKg => PurchaseFiscalReconciliationRules.KgFactor(UnitOfMeasureCode, null) == 1m;
    }

    /// <summary>Kg e R$ por linha de nota: vários vínculos da mesma linha (uma entrega cada) são uma linha só do extrato.</summary>
    private static async Task<Dictionary<Guid, Linked>> LinkedAsync(IQueryable<FiscalCoverageLink> links) =>
        await links.GroupBy(l => l.PurchaseInvoiceItemKey!.Value)
            .Select(g => new { g.Key, Kg = g.Sum(l => l.Quantity), Amount = g.Sum(l => l.Amount) })
            .ToDictionaryAsync(g => g.Key, g => new Linked(g.Kg, g.Amount));

    private static async Task<List<PurchaseFiscalLine>> PurchaseFiscalLinesAsync(IQueryable<PurchaseInvoiceItem> lines) =>
        await lines.AsNoTracking()
            .Where(i => i.PurchaseInvoice!.InvoiceStatus != InvoiceStatus.Cancelled)
            .Select(i => new PurchaseFiscalLine(
                i.Key!.Value, i.Quantity, i.UnitPrice, i.ComplementAmount, i.IcmsValue, i.UnitOfMeasureCode, i.Cfop, i.UsageName,
                i.PurchaseInvoice!.InvoiceType, i.PurchaseInvoice.InvoiceStatus, i.PurchaseInvoice.IssueDate,
                i.PurchaseInvoice.TaxDocumentNumber, i.PurchaseInvoice.TaxDocumentSeries, i.PurchaseInvoice.InvoiceNumber,
                i.PurchaseInvoice.FutureDeliveryRole))
            .ToListAsync();

    /// <summary>
    /// A remessa de entrega futura aparece sem quantidade nem valor: a NF mãe já fatura a mesma mercadoria e gera o título
    /// (GAC-1226 parte B). Zerada na linha, e não só no quadro, porque o template soma as linhas no rodapé da seção.
    /// </summary>
    private static ContractStatementRowDto PurchaseFiscalRow(PurchaseFiscalLine i)
    {
        var sign = i.InvoiceType == PurchaseInvoiceType.Return ? -1m : 1m;
        var isComplement = i.InvoiceType is PurchaseInvoiceType.ValueComplement or PurchaseInvoiceType.IcmsComplement;
        var isRemittance = i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance;
        var quantity = isComplement || isRemittance ? 0m : sign * i.Quantity;
        var amount = isRemittance ? 0m : i.InvoiceType switch
        {
            PurchaseInvoiceType.ValueComplement => i.ComplementAmount,
            PurchaseInvoiceType.IcmsComplement => 0m,
            _ => sign * i.Amount,
        };
        return Fiscal(new ContractStatementRowDto
        {
            Date = Day(i.IssueDate),
            Document = InvoiceRef(i.TaxDocumentNumber ?? i.InvoiceNumber, i.TaxDocumentSeries),
            Movement = isRemittance ? "Remessa" : PurchaseInvoiceTypeText(i.InvoiceType),
            Detail1 = CfopUsage(i.Cfop, i.UsageName),
            Detail2 = InvoiceStatusText(i.InvoiceStatus),
            Q1 = quantity,
            Price = isComplement || isRemittance ? 0m : i.UnitPrice,
            A1 = amount,
            A2 = sign * i.IcmsValue,
        });
    }

    // ------------------------------------------------------------------ venda

    public async Task<StatementData> SalesAsync(Guid key)
    {
        var context = db.Context;
        var contract = await context.SalesContracts.AsNoTracking()
                           .FirstOrDefaultAsync(c => c.Key == key)
                       ?? throw new NotFoundException("Contrato de venda não encontrado.");

        var position = (await ContractPositionData.SalesPositionsAsync(
            context, context.SalesContracts.Where(c => c.Key == key))).Single();

        var rows = new List<ContractStatementRowDto>();

        var allocations = await context.SalesContractsAllocations.AsNoTracking()
            .Where(a => a.SalesContractKey == key)
            .Select(a => new
            {
                a.Volume, a.Origin, a.OwnsDeliveryDifference,
                a.SalesInvoiceItem!.Quantity, a.SalesInvoiceItem.DeliveredQuantity, a.SalesInvoiceItem.QuantityLoss,
                a.SalesInvoiceItem.ReturnedQuantityAtDelivery,
                ItemDeliveryStatus = a.SalesInvoiceItem.DeliveryStatus,
                a.SalesInvoiceItem.SalesInvoice!.InvoiceDate, a.SalesInvoiceItem.SalesInvoice.TaxDocumentNumber,
                a.SalesInvoiceItem.SalesInvoice.TaxDocumentSeries, a.SalesInvoiceItem.SalesInvoice.InvoiceNumber,
                a.SalesInvoiceItem.SalesInvoice.TruckCode,
            })
            .ToListAsync();

        foreach (var a in allocations.OrderBy(a => a.InvoiceDate).ThenBy(a => a.TaxDocumentNumber, StringComparer.Ordinal))
        {
            var closed = a.ItemDeliveryStatus == SalesInvoiceDeliveryStatus.Closed;
            // Sobra(+)/quebra(−) só na linha dona da diferença e com a entrega conferida
            // (ContractPositionData.SalesShortageQuery). O entregue é alocado + sobra/quebra.
            var difference = a.OwnsDeliveryDifference && closed
                ? (a.DeliveredQuantity - a.QuantityLoss) - (a.Quantity - a.ReturnedQuantityAtDelivery)
                : 0m;
            rows.Add(SalesPhysical(new ContractStatementRowDto
            {
                Date = Day(a.InvoiceDate),
                Document = InvoiceRef(a.TaxDocumentNumber ?? a.InvoiceNumber, a.TaxDocumentSeries),
                Movement = SalesOriginText(a.Origin),
                Detail1 = a.TruckCode ?? "",
                Detail2 = closed ? "Conferida" : "Em aberto",
                Q1 = a.Quantity,
                Q2 = closed ? a.DeliveredQuantity : 0m,
                Q3 = difference,
                Q4 = a.Volume,
            }));
        }

        var washouts = await context.SalesContractsWashouts.AsNoTracking()
            .Where(w => w.SalesContractKey == key
                        && (w.Status == SalesContractWashoutStatus.InApproval
                            || w.Status == SalesContractWashoutStatus.Approved))
            .OrderBy(w => w.Sequence)
            .ToListAsync();
        foreach (var w in washouts)
            rows.Add(SalesPhysical(WashoutRow(w.Sequence, w.CreatedAt, w.Status.ToString(), w.FixedVolume + w.UnfixedVolume)));

        var items = await context.SalesInvoicesItems.AsNoTracking()
            .Where(i => i.SalesContractKey == key && i.SalesInvoice!.InvoiceStatus != InvoiceStatus.Cancelled)
            .Select(i => new
            {
                i.Quantity, i.UnitPrice, i.IcmsValue, i.Cfop, i.UsageName,
                i.SalesInvoice!.InvoiceType, i.SalesInvoice.InvoiceStatus, i.SalesInvoice.InvoiceDate,
                i.SalesInvoice.TaxDocumentNumber, i.SalesInvoice.TaxDocumentSeries, i.SalesInvoice.InvoiceNumber,
            })
            .ToListAsync();

        foreach (var i in items.OrderBy(i => i.InvoiceDate).ThenBy(i => i.TaxDocumentNumber, StringComparer.Ordinal))
        {
            var sign = i.InvoiceType == SalesInvoiceType.Return ? -1m : 1m;
            var isComplement = i.InvoiceType == SalesInvoiceType.IcmsComplement;
            rows.Add(Fiscal(new ContractStatementRowDto
            {
                Date = Day(i.InvoiceDate),
                Document = InvoiceRef(i.TaxDocumentNumber ?? i.InvoiceNumber, i.TaxDocumentSeries),
                Movement = SalesInvoiceTypeText(i.InvoiceType),
                Detail1 = CfopUsage(i.Cfop, i.UsageName),
                Detail2 = InvoiceStatusText(i.InvoiceStatus ?? InvoiceStatus.Pending),
                Q1 = isComplement ? 0m : sign * i.Quantity,
                Price = isComplement ? 0m : i.UnitPrice,
                A1 = isComplement ? 0m : sign * Round2(i.Quantity * i.UnitPrice),
                A2 = sign * i.IcmsValue,
            }));
        }

        var fixations = await context.SalesContractsPriceFixations.AsNoTracking()
            .Where(f => f.SalesContractKey == key && f.Status == PriceFixationStatus.Confirmed)
            .Select(f => new FixationLine(f.FixationDate, f.FinancialDueDate, f.FixationVolume, f.FixationPrice))
            .ToListAsync();

        var financial = await FinancialAsync(rows,
            context.FinancialDocuments.Where(d => d.SalesContractKey == key), FinancialDirection.Receivable);

        if (contract.Type == ContractType.ToBeDetermined)
            AddFixations(rows, fixations);

        var header = Header(
            contract.Code, contract.Type, contract.Status, contract.CardCode, contract.CardName,
            contract.ItemCode, contract.ItemName, await HarvestNameAsync(contract.HarvestSeasonCode),
            contract.UnitOfMeasureCode, contract.DeliveryStartDate, contract.DeliveryEndDate,
            contract.TotalVolume, contract.Price, contract.StandardCurrency, FreightText(contract.FreightTerms),
            contract.StandardCashFlowDate, contract.PaymentTerms);

        var contractValue = ContractValue(contract.Type, contract.TotalVolume, contract.Price, fixations);
        var summary = Summary(ContractStatementSide.Sales, position, contract.UnitOfMeasureCode, contractValue, rows, financial);
        return new StatementData(Order(rows), header, summary);
    }

    private async Task<string> HarvestNameAsync(string code) =>
        await db.Context.HarvestSeasons.AsNoTracking().Where(h => h.Code == code).Select(h => h.Name).FirstOrDefaultAsync()
        ?? code;

    // ------------------------------------------------------------------ financeiro (comum)

    /// <summary>Totais do financeiro que não viram linha: provisórios e retenções.</summary>
    public sealed record FinancialTotals(decimal ProvisionalOpen, decimal Withholdings, decimal AdvanceUnapplied);

    private async Task<FinancialTotals> FinancialAsync(
        List<ContractStatementRowDto> rows, IQueryable<FinancialDocument> documents, FinancialDirection contractDirection)
    {
        var docs = await documents.AsNoTracking()
            .Where(d => d.Status != FinancialDocumentStatus.Canceled)
            .ToListAsync();

        decimal Sign(FinancialDocument d) => d.Direction == contractDirection ? 1m : -1m;

        var listed = docs
            .Where(d => d.Nature is not (FinancialDocumentNature.Provisional or FinancialDocumentNature.TaxWithholding))
            .OrderBy(d => d.DueDate).ThenBy(d => d.Code, StringComparer.Ordinal)
            .ToList();

        foreach (var d in listed)
        {
            var sign = Sign(d);
            rows.Add(Titles(new ContractStatementRowDto
            {
                Date = Day(d.DueDate),
                Document = d.Code ?? "",
                Movement = NatureText(d.Nature),
                Detail1 = OriginText(d.OriginType),
                Detail2 = DocumentStatusText(d.Status),
                A1 = sign * d.NetAmount,
                A2 = sign * d.SettledAmount,
                A3 = sign * d.OpenAmount,
            }));
        }

        var listedKeys = listed.Select(d => d.Key).ToList();
        var byKey = listed.ToDictionary(d => d.Key);
        var settlements = await db.Context.FinancialSettlements.AsNoTracking()
            .Where(s => listedKeys.Contains(s.FinancialDocumentKey))
            .Select(s => new
            {
                s.FinancialDocumentKey, s.SettlementDate, s.Amount, s.Origin, s.FinancialAccountCode,
                AccountName = s.FinancialAccount!.Name,
            })
            .ToListAsync();

        foreach (var s in settlements.OrderBy(s => s.SettlementDate))
        {
            var doc = byKey[s.FinancialDocumentKey];
            rows.Add(Settlements(new ContractStatementRowDto
            {
                Date = Day(s.SettlementDate),
                Document = doc.Code ?? "",
                Movement = SettlementOriginText(s.Origin),
                Detail1 = string.IsNullOrWhiteSpace(s.FinancialAccountCode)
                    ? ""
                    : $"{s.FinancialAccountCode} {s.AccountName}".Trim(),
                A1 = Sign(doc) * s.Amount,
            }));
        }

        var provisionalOpen = docs.Where(d => d.Nature == FinancialDocumentNature.Provisional).Sum(d => Sign(d) * d.OpenAmount);
        var withholdings = docs.Where(d => d.Nature == FinancialDocumentNature.TaxWithholding).Sum(d => d.NetAmount);
        // Adiantamento pago e ainda não compensado contra firme: crédito que abate o saldo.
        var advanceUnapplied = docs.Where(d => d.Nature == FinancialDocumentNature.Advance)
            .Sum(d => Sign(d) * Math.Max(0m, d.SettledAmount - d.AppliedAmount));

        return new FinancialTotals(provisionalOpen, withholdings, advanceUnapplied);
    }

    // ------------------------------------------------------------------ quadro de saldos

    private static string Summary(
        ContractStatementSide side, ContractPosition position, string uom, decimal contractValue,
        List<ContractStatementRowDto> rows, FinancialTotals financial)
    {
        var fiscal = rows.Where(r => r.Section == FiscalSection).ToList();
        var titles = rows.Where(r => r.Section == TitlesSection).ToList();

        var invoicedQty = fiscal.Sum(r => r.Q1);
        var fiscalValue = fiscal.Sum(r => r.A1);
        // Títulos que espelham as notas: firme e devolução. Washout e adiantamento ficam fora da comparação.
        var invoiceTitles = titles
            .Where(r => r.Movement is "Firme" or "Devolução" && r.Detail1 != "Washout")
            .Sum(r => r.A1);
        var settled = titles.Sum(r => r.A2);
        var open = titles.Where(r => r.Movement != "Adiantamento").Sum(r => r.A3);
        var verb = side == ContractStatementSide.Purchase ? "pagar" : "receber";

        var sb = new StringBuilder();
        void Line(string label, string value) => sb.AppendLine($"{label.PadRight(46, '.')}: {value,22}");
        string Qty(decimal v) => $"{v.ToString("N3", PtBr)} {uom}";
        string Money(decimal v) => v.ToString("N2", PtBr);

        sb.AppendLine("FÍSICO");
        Line("  Quantidade contratada ", Qty(position.Contracted));
        Line("  Entregue ", Qty(position.Delivered));
        Line("  Washout ", Qty(position.WashedOut));
        Line("  Saldo físico ", Qty(position.Balance));
        sb.AppendLine();
        sb.AppendLine("FISCAL");
        Line("  Quantidade faturada (líquida de devoluções) ", Qty(invoicedQty));
        Line("  Diferença físico × fiscal ", Qty(position.Delivered - invoicedQty));
        Line("  Valor contratado ", Money(contractValue));
        Line("  Valor fiscal (líquido) ", Money(fiscalValue));
        sb.AppendLine();
        sb.AppendLine("FINANCEIRO");
        Line("  Títulos firmes (líquidos de devoluções) ", Money(invoiceTitles));
        Line("  Diferença fiscal × financeiro ", Money(fiscalValue - invoiceTitles));
        Line("  Baixado ", Money(settled));
        Line("  Em aberto ", Money(open));
        Line("  Adiantamento não compensado ", Money(financial.AdvanceUnapplied));
        Line($"  Saldo a {verb} ", Money(open - financial.AdvanceUnapplied));
        Line("  Saldo provisório a faturar ", Money(financial.ProvisionalOpen));
        if (financial.Withholdings != 0m)
            Line("  Retenções ", Money(financial.Withholdings));

        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------ cabeçalho

    private static string Header(
        string? code, ContractType type, ContractStatus? status, string cardCode, string? cardName,
        string itemCode, string? itemName, string? harvest, string uom, DateTime start, DateTime end,
        decimal volume, decimal price, CurrencyType? currency, string freight, DateTime? dueDate, string? paymentTerms)
    {
        var currencyText = currency == CurrencyType.Usd ? "US$" : "R$";
        var typeText = type == ContractType.Fixed ? "Preço fixo" : "A fixar";
        var sb = new StringBuilder();
        sb.AppendLine($"Contrato: {code}   Tipo: {typeText}   Situação: {ContractStatusText(status)}");
        sb.AppendLine($"Parceiro: {cardCode} - {cardName}");
        sb.AppendLine($"Produto: {itemCode} - {itemName}   Safra: {harvest}   Entrega: {Day(start)} a {Day(end)}");
        var priceText = type == ContractType.Fixed
            ? $"   Preço: {currencyText} {price.ToString("N4", PtBr)}   Valor: {currencyText} {Round2(volume * price).ToString("N2", PtBr)}"
            : "";
        sb.Append($"Quantidade: {volume.ToString("N3", PtBr)} {uom}{priceText}   Frete: {freight}");
        if (dueDate is not null)
            sb.Append($"   Vencimento: {Day(dueDate)}");
        if (!string.IsNullOrWhiteSpace(paymentTerms))
            sb.Append($"\nCondição: {paymentTerms}");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ seções

    private static ContractStatementRowDto PurchasePhysical(ContractStatementRowDto r)
    {
        r.Section = PhysicalSection;
        r.SectionTitle = "MOVIMENTAÇÃO FÍSICA";
        (r.HDate, r.HDocument, r.HMovement, r.HDetail1, r.HDetail2) = ("Data", "Romaneio", "Movimento", "Placa", "NF produtor");
        (r.HQ1, r.HQ2, r.HQ3, r.HQ4) = ("Peso bruto", "Descontos", "Peso líquido", "Alocado");
        return r;
    }

    private static ContractStatementRowDto SalesPhysical(ContractStatementRowDto r)
    {
        r.Section = PhysicalSection;
        r.SectionTitle = "MOVIMENTAÇÃO FÍSICA";
        (r.HDate, r.HDocument, r.HMovement, r.HDetail1, r.HDetail2) = ("Data", "NF/Série", "Origem", "Placa", "Entrega");
        (r.HQ1, r.HQ2, r.HQ3, r.HQ4) = ("Qtd. nota", "Peso destino", "Sobra/Quebra", "Alocado");
        return r;
    }

    private static ContractStatementRowDto WashoutRow(int sequence, DateTime? createdAt, string status, decimal volume) => new()
    {
        Date = Day(createdAt),
        Document = $"Washout {sequence}",
        Movement = "Washout",
        Detail2 = status == nameof(PurchaseContractWashoutStatus.Approved) ? "Aprovado" : "Em aprovação",
        Q4 = volume,
    };

    private static ContractStatementRowDto Fiscal(ContractStatementRowDto r)
    {
        r.Section = FiscalSection;
        r.SectionTitle = "DOCUMENTOS FISCAIS";
        (r.HDate, r.HDocument, r.HMovement, r.HDetail1, r.HDetail2) = ("Emissão", "NF/Série", "Tipo", "CFOP/Natureza", "Situação");
        (r.HQ1, r.HPrice, r.HA1, r.HA2) = ("Quantidade", "Preço", "Valor", "ICMS");
        return r;
    }

    private static ContractStatementRowDto Titles(ContractStatementRowDto r)
    {
        r.Section = TitlesSection;
        r.SectionTitle = "TÍTULOS FINANCEIROS";
        (r.HDate, r.HDocument, r.HMovement, r.HDetail1, r.HDetail2) = ("Vencimento", "Título", "Natureza", "Origem", "Situação");
        (r.HA1, r.HA2, r.HA3) = ("Valor", "Baixado", "Em aberto");
        return r;
    }

    private static ContractStatementRowDto Settlements(ContractStatementRowDto r)
    {
        r.Section = SettlementsSection;
        r.SectionTitle = "BAIXAS";
        (r.HDate, r.HDocument, r.HMovement, r.HDetail1) = ("Data", "Título", "Tipo", "Conta");
        r.HA1 = "Valor";
        return r;
    }

    private sealed record FixationLine(DateTime? Date, DateTime? DueDate, decimal Volume, decimal Price);

    private static void AddFixations(List<ContractStatementRowDto> rows, List<FixationLine> fixations)
    {
        foreach (var f in fixations.OrderBy(f => f.Date))
        {
            rows.Add(new ContractStatementRowDto
            {
                Section = FixationsSection,
                SectionTitle = "FIXAÇÕES DE PREÇO",
                Date = Day(f.Date),
                Detail1 = Day(f.DueDate),
                Q1 = f.Volume,
                Price = f.Price,
                A1 = Round2(f.Volume * f.Price),
                HDate = "Data", HDetail1 = "Vencimento", HQ1 = "Volume", HPrice = "Preço", HA1 = "Valor",
            });
        }
    }

    private static decimal ContractValue(ContractType type, decimal volume, decimal price, List<FixationLine> fixations) =>
        type == ContractType.Fixed
            ? Round2(volume * price)
            : fixations.Sum(f => Round2(f.Volume * f.Price));

    // A ordem de inserção dentro da seção já é a cronológica; aqui só agrupa as seções.
    private static List<ContractStatementRowDto> Order(List<ContractStatementRowDto> rows) =>
        rows.Select((r, i) => (r, i)).OrderBy(x => x.r.Section).ThenBy(x => x.i).Select(x => x.r).ToList();

    // ------------------------------------------------------------------ textos

    private static string Day(DateTime? date) => date?.ToString("dd/MM/yyyy", PtBr) ?? "";

    private static decimal Round2(decimal v) => decimal.Round(v, 2, MidpointRounding.ToEven);

    private static string InvoiceRef(string? number, string? series) =>
        string.IsNullOrWhiteSpace(number) ? "" :
        string.IsNullOrWhiteSpace(series) ? number : $"{number}/{series}";

    private static string CfopUsage(string? cfop, string? usage) =>
        string.Join(" ", new[] { cfop, usage }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static string PurchaseMovement(StorageTransactionType type) => type switch
    {
        StorageTransactionType.Purchase => "Compra",
        StorageTransactionType.Receipt => "Entrada",
        StorageTransactionType.PurchaseReturn => "Devolução",
        StorageTransactionType.PurchaseQtyComplement => "Compl. quantidade",
        StorageTransactionType.PurchasePriceComplement => "Compl. valor",
        StorageTransactionType.PurchaseDischargeLoss => "Quebra descarga",
        StorageTransactionType.PurchaseDischargeGain => "Sobra descarga",
        StorageTransactionType.ShipmentReleased => "Embarque",
        StorageTransactionType.Transfer => "Transferência",
        StorageTransactionType.TransshipmentReceipt => "Transbordo",
        // GAC-1214: alocações derivadas da liberação de devolução — a devolução (12 gerador) devolve
        // saldo ao contrato e a reentrega (7/13 da liberação) volta a consumi-lo.
        StorageTransactionType.SalesShipmentReturn => "Devolução",
        StorageTransactionType.SalesShipment => "Reentrega",
        StorageTransactionType.WarehouseLoss => "Reentrega (perda)",
        _ => type.ToString(),
    };

    private static string SalesOriginText(SalesContractAllocationOrigin origin) => origin switch
    {
        SalesContractAllocationOrigin.Billing => "Faturamento",
        SalesContractAllocationOrigin.Reallocation => "Realocação",
        SalesContractAllocationOrigin.Return => "Devolução",
        SalesContractAllocationOrigin.Backfill => "Carga inicial",
        SalesContractAllocationOrigin.Reconciliation => "Conciliação",
        SalesContractAllocationOrigin.FiscalAdjustment => "Ajuste fiscal",
        _ => origin.ToString(),
    };

    private static string PurchaseInvoiceTypeText(PurchaseInvoiceType type) => type switch
    {
        PurchaseInvoiceType.Normal => "Normal",
        PurchaseInvoiceType.Return => "Devolução",
        PurchaseInvoiceType.ValueComplement => "Compl. valor",
        PurchaseInvoiceType.IcmsComplement => "Compl. ICMS",
        _ => type.ToString(),
    };

    private static string SalesInvoiceTypeText(SalesInvoiceType type) => type switch
    {
        SalesInvoiceType.Normal => "Normal",
        SalesInvoiceType.Return => "Devolução",
        SalesInvoiceType.IcmsComplement => "Compl. ICMS",
        SalesInvoiceType.Complement => "Complemento",
        SalesInvoiceType.FiscalReturn => "Devolução fiscal",
        _ => type.ToString(),
    };

    private static string InvoiceStatusText(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Pending => "Pendente",
        InvoiceStatus.Confirmed => "Confirmada",
        InvoiceStatus.Cancelled => "Cancelada",
        InvoiceStatus.Returned => "Devolvida",
        _ => status.ToString(),
    };

    private static string NatureText(FinancialDocumentNature nature) => nature switch
    {
        FinancialDocumentNature.Provisional => "Provisório",
        FinancialDocumentNature.Firm => "Firme",
        FinancialDocumentNature.Advance => "Adiantamento",
        FinancialDocumentNature.TaxWithholding => "Retenção",
        FinancialDocumentNature.PurchaseReturn or FinancialDocumentNature.SalesReturn => "Devolução",
        _ => nature.ToString(),
    };

    private static string OriginText(FinancialDocumentOrigin origin) => origin switch
    {
        FinancialDocumentOrigin.Manual => "Manual",
        FinancialDocumentOrigin.PurchaseContractPriceFixation or FinancialDocumentOrigin.SalesContractPriceFixation => "Fixação",
        FinancialDocumentOrigin.PurchaseInvoice or FinancialDocumentOrigin.OtherPurchaseInvoice => "Doc. entrada",
        FinancialDocumentOrigin.SalesInvoice or FinancialDocumentOrigin.SalesInvoiceNoContract => "Doc. saída",
        FinancialDocumentOrigin.PurchaseContractWashout or FinancialDocumentOrigin.SalesContractWashout => "Washout",
        FinancialDocumentOrigin.PurchaseFiscalReconciliation => "Conciliação fiscal",
        FinancialDocumentOrigin.FinancialDocument => "Título",
        _ => origin.ToString(),
    };

    private static string DocumentStatusText(FinancialDocumentStatus status) => status switch
    {
        FinancialDocumentStatus.Open => "Aberto",
        FinancialDocumentStatus.PartiallySettled => "Baixado parcial",
        FinancialDocumentStatus.Settled => "Baixado",
        FinancialDocumentStatus.Canceled => "Cancelado",
        _ => status.ToString(),
    };

    private static string SettlementOriginText(FinancialSettlementOrigin origin) => origin switch
    {
        FinancialSettlementOrigin.Manual => "Baixa",
        FinancialSettlementOrigin.Reversal => "Estorno",
        FinancialSettlementOrigin.InvoiceOffset => "Composição",
        FinancialSettlementOrigin.AdvanceApplication => "Compensação adiant.",
        FinancialSettlementOrigin.Netting => "Encontro de contas",
        FinancialSettlementOrigin.AdvanceRefund => "Devolução adiant.",
        FinancialSettlementOrigin.Dation => "Dação",
        FinancialSettlementOrigin.AdvanceTransfer => "Transferência adiant.",
        _ => origin.ToString(),
    };

    public static string FreightText(FreightTerms terms) => terms switch
    {
        FreightTerms.Cif => "CIF",
        FreightTerms.Fob => "FOB",
        FreightTerms.Ter => "Terceiros",
        FreightTerms.None => "Sem frete",
        _ => terms.ToString(),
    };

    private static string ContractStatusText(ContractStatus? status) => status switch
    {
        ContractStatus.Draft => "Rascunho",
        ContractStatus.Approved => "Aprovado",
        ContractStatus.Finished => "Encerrado",
        ContractStatus.Canceled => "Cancelado",
        ContractStatus.InApproval => "Em aprovação",
        ContractStatus.Rejected => "Rejeitado",
        _ => "",
    };
}
