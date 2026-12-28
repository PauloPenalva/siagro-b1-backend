using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// As consultas da leitura da cobertura de compra (Tarefa 15) traduzem para SQL Server. O InMemory avalia LINQ que o SQL Server
/// recusaria; aqui o provedor real monta o SQL (<c>ToQueryString</c>) sem abrir conexão. Cada teste cobre uma consulta do
/// <see cref="PurchaseCoverageSummaryService"/> e confere que o filtro de lado, de situação e de chave foi para o SQL.
/// </summary>
public class PurchaseCoverageSummarySqlTranslationTests
{
    private static readonly List<Guid> Keys = [Guid.NewGuid(), Guid.NewGuid()];

    private static AppDbContext SqlServer() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

    [Fact]
    public void Links_of_lines_and_of_the_contract_translate_with_the_side_filter_and_the_joins()
    {
        using var ctx = SqlServer();

        var ofLines = PurchaseCoverageSummaryService.LinksOfLines(ctx, Keys).ToQueryString();
        var ofContract = PurchaseCoverageSummaryService.LinksOfContract(ctx, Guid.NewGuid()).ToQueryString();
        var ofDeliveries = PurchaseCoverageSummaryService.LiveLinksOfDeliveries(ctx, Guid.NewGuid(), Keys).ToQueryString();

        foreach (var sql in new[] { ofLines, ofContract, ofDeliveries })
        {
            Assert.Contains("FISCAL_COVERAGE_LINKS", sql);
            Assert.Contains("[Side]", sql);
            Assert.Contains("PURCHASE_INVOICES", sql);
            Assert.Contains("PURCHASE_CONTRACTS", sql);
            Assert.Contains("STORAGE_TRANSACTIONS", sql);
        }

        Assert.Contains("[Status]", ofDeliveries);
    }

    /// <summary>
    /// GAC-1226 parte B, spec §7.3: a cobertura das entregas filtra <c>Kind = Invoice</c> no banco; o teto da linha soma
    /// todas as naturezas; as listas trazem o <c>Kind</c> sem filtrar.
    /// </summary>
    [Fact]
    public void Delivery_coverage_filters_the_kind_in_the_database_and_the_line_ceiling_does_not()
    {
        using var ctx = SqlServer();
        const string onlyInvoice = "[Kind] = 0";

        var ofDeliveries = PurchaseCoverageSummaryService.LiveLinksOfDeliveries(ctx, Guid.NewGuid(), Keys).ToQueryString();
        var reconciliation = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationQuery.LinksQuery(ctx, Keys, coverage: true).ToQueryString();
        foreach (var sql in new[] { ofDeliveries, reconciliation })
        {
            Assert.Contains(onlyInvoice, sql);
            Assert.Contains("[Side] = 1", sql);
            Assert.Contains("[Status] <> 2", sql);
        }

        Assert.DoesNotContain("[Kind]", PurchaseCoverageSummaryService.LinkedByLine(ctx, Keys).ToQueryString());
        foreach (var sql in new[]
                 {
                     PurchaseCoverageSummaryService.LinksOfLines(ctx, Keys).ToQueryString(),
                     PurchaseCoverageSummaryService.LinksOfContract(ctx, Guid.NewGuid()).ToQueryString(),
                 })
        {
            Assert.Contains("[Kind]", sql);
            Assert.DoesNotContain(onlyInvoice, sql);
        }
    }

    /// <summary>A caixa de recebidos: vínculos só <c>Invoice</c>; os documentos de entrega futura e as mães das remessas saem por chave.</summary>
    [Fact]
    public void Inbox_situation_filters_the_kind_and_finds_the_mothers_in_the_database()
    {
        using var ctx = SqlServer();

        Assert.Contains("[Kind] = 0", ReceivedDfeCoverageSituationCalculator.OwnLinks(ctx, [1, 2]).ToQueryString());
        Assert.Contains("[Kind] = 0", ReceivedDfeCoverageSituationCalculator.CounterNoteLinks(ctx, [1, 2]).ToQueryString());

        var documents = ReceivedDfeCoverageSituationCalculator.FutureDeliveryDocuments(ctx, [1, 2]).ToQueryString();
        Assert.Contains($"[FutureDeliveryRole] <> {(int)PurchaseFutureDeliveryRole.None}", documents);
        Assert.Contains("[RowId]", documents);
        var mothers = ReceivedDfeCoverageSituationCalculator.Mothers(ctx, Keys).ToQueryString();
        Assert.Contains($"[FutureDeliveryRole] = {(int)PurchaseFutureDeliveryRole.Mother}", mothers);
        Assert.DoesNotContain("[CardCode]", documents + mothers);
    }

    [Fact]
    public void Line_totals_are_grouped_by_line_in_the_database()
    {
        using var ctx = SqlServer();

        var linked = PurchaseCoverageSummaryService.LinkedByLine(ctx, Keys).ToQueryString();
        var planned = PurchaseCoverageSummaryService.PlannedByLine(ctx, Keys).ToQueryString();
        var plans = PurchaseCoverageSummaryService.PlansOfLines(ctx, Keys).ToQueryString();

        Assert.Contains("GROUP BY", linked);
        Assert.Contains("SUM(", linked);
        Assert.Contains("[Status]", linked);
        Assert.Contains("PURCHASE_COVERAGE_PLANS", planned);
        Assert.Contains("GROUP BY", planned);
        Assert.Contains("PURCHASE_COVERAGE_PLANS", plans);
    }

    [Fact]
    public void Firms_of_links_are_filtered_by_origin_and_status_in_the_database()
    {
        using var ctx = SqlServer();

        var sql = PurchaseCoverageSummaryService.FirmsOfLinks(ctx, Keys).ToQueryString();

        Assert.Contains("[OriginType]", sql);
        Assert.Contains("[OriginKey]", sql);
        Assert.Contains("[Status]", sql);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Offered_contracts_translate_with_and_without_the_same_item(bool requireSameItem)
    {
        using var ctx = SqlServer();

        var sql = PurchaseCoverageSummaryService.OfferedContracts(ctx, ["F0001", "F0002"], "SOJA", requireSameItem).ToQueryString();

        Assert.Contains("PURCHASE_CONTRACTS", sql);
        Assert.Contains("[CardCode]", sql);
        Assert.Contains("[Status]", sql);
        Assert.Equal(requireSameItem, sql.Contains("[ItemCode] = @", StringComparison.Ordinal));
    }

    [Fact]
    public void Allocations_translate_with_and_without_the_linkable_filter()
    {
        using var ctx = SqlServer();
        var contract = Guid.NewGuid();

        var all = PurchaseCoverageSummaryService.AllocationRows(ctx, contract).ToQueryString();
        var linkable = PurchaseCoverageSummaryService.AllocationRows(ctx, contract,
            [StorageTransactionType.Purchase, StorageTransactionType.PurchaseDischargeGain], "SOJA").ToQueryString();

        Assert.Contains("PURCHASE_CONTRACTS_ALLOCATIONS", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[PurchaseTransactionChangeKey]", all);
        Assert.Contains("[PurchaseTransactionChangeKey]", linkable);
        Assert.Contains("[TransactionStatus]", linkable);
        Assert.Contains("[TransactionType]", linkable);
        Assert.Contains("[ItemCode]", linkable);
    }

    /// <summary>Revisão final (I1, I4): consultas novas do interceptor e da marca de "conciliado" traduzem para SQL Server.</summary>
    [Fact]
    public void Review_fix_queries_translate_to_sql_server()
    {
        using var ctx = SqlServer();

        var planOfLine = SiagroB1.Infra.Interceptors.PurchaseFiscalReconciliationCleanupInterceptor.PlansOfLine(ctx, Guid.NewGuid())
            .Select(p => new { p.Key, p.Quantity }).ToQueryString();
        var plansOfInvoices = SiagroB1.Infra.Interceptors.PurchaseFiscalReconciliationCleanupInterceptor.PlansOfInvoices(ctx, Keys)
            .ToQueryString();
        var stamped = SiagroB1.Infra.FiscalCoverage.PurchaseReconciledStamp.Stamped(ctx, Keys).ToQueryString();

        Assert.Contains("PURCHASE_COVERAGE_PLANS", planOfLine);
        Assert.Contains("PURCHASE_COVERAGE_PLANS", plansOfInvoices);
        Assert.Contains("PURCHASE_INVOICES_ITEMS", plansOfInvoices, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[FiscalReconciledAt] IS NOT NULL", stamped);

        var oldOfInvoice = SiagroB1.Infra.FiscalCoverage.PurchaseCoverageDeleteGuard.OldRowsOfInvoice(ctx, Guid.NewGuid())
            .Select(r => new { r.Key, r.ConvertedAt }).ToQueryString();
        var oldOfLines = SiagroB1.Infra.FiscalCoverage.PurchaseCoverageDeleteGuard.OldRowsOfLines(ctx, Keys)
            .Select(r => new { r.Key, r.ConvertedAt }).ToQueryString();
        Assert.Contains("PURCHASE_FISCAL_RECONCILIATIONS", oldOfInvoice);
        Assert.Contains("[ConvertedAt]", oldOfInvoice);
        Assert.Contains("PURCHASE_FISCAL_RECONCILIATIONS", oldOfLines);
    }
}
