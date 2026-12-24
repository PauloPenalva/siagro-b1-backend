using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 parte A, achado I1 da revisão final: a devolução física (recusa de carga, "Confirmar" de uma devolução) não
/// passa de <c>linha − (devoluções físicas + fiscais vivas)</c>, e a lista de documentos recusáveis oferece o mesmo teto.
/// Venda de 30 t da carga, devolução fiscal de 9 t (30%): 24 t (80%) recusadas, 21 t (70%) aceitas; com a devolução
/// fiscal cancelada, 30 t aceitas; STANDALONE igual a antes. O retorno de documento legado
/// (<c>SalesInvoicesReturnService</c>) é coberto em <c>SalesInvoicesReturnServiceTests</c>.
/// </summary>
public class PhysicalReturnFiscalGuardTests
{
    private const string User = "tester";
    private const string FiscalReturnNumber = "000000077";

    private static async Task<(NfeLoadRefusalScenario S, SalesInvoice Sale, Guid FiscalReturnKey)> SeedAsync(
        string erp, InvoiceStatus fiscalReturnStatus = InvoiceStatus.Confirmed)
    {
        var s = await NfeLoadRefusalTestSeed.SeedAsync();
        // Em SAPB1 a venda é a emitida pelo Siagro no SAP (esboço e nota), como a que a devolução fiscal exige.
        if (erp == "SAPB1")
            await NfeLoadRefusalTestSeed.ConfigureSapB1Async(s, s.SaleKeys[0]);
        var sale = await s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync(i => i.Key == s.SaleKeys[0]);

        var fiscalReturn = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = sale.CardCode, CardName = sale.CardName,
            InvoiceType = SalesInvoiceType.FiscalReturn, InvoiceStatus = fiscalReturnStatus, InvoiceNumber = "000009001",
            TaxDocumentNumber = FiscalReturnNumber, InvoiceDate = sale.InvoiceDate, SalesInvoiceOriginKey = sale.Key,
            IsNfeReturn = true, TaxDocumentKind = TaxDocumentKind.Nfe,
        };
        fiscalReturn.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", UnitOfMeasureCode = "KG",
            Quantity = 9_000m, UnitPrice = 2m, SalesInvoiceItemOriginKey = sale.Items.Single().Key,
        });
        s.Db.Context.SalesInvoices.Add(fiscalReturn);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        return (s, sale, fiscalReturn.Key);
    }

    private static string Message(SalesInvoice sale) =>
        $"A NF {sale.TaxDocumentNumber} tem devolução fiscal {FiscalReturnNumber} de 9.000,000 KG: " +
        "cancele-a antes de devolver esta quantidade.";

    private static Task<int> PhysicalReturnsAsync(NfeLoadRefusalScenario s) =>
        TestDb.CreateUnitOfWork(s.DatabaseName).Context.SalesInvoices.AsNoTracking()
            .CountAsync(i => i.InvoiceType == SalesInvoiceType.Return);

    private static Task<RefusalResult> RefuseAsync(NfeLoadRefusalScenario s, Guid saleKey, decimal quantity, string erp) =>
        NfeLoadRefusalTestSeed.RefuseService(TestDb.CreateUnitOfWork(s.DatabaseName), erp).ExecuteAsync(
            new RefusalRequest(s.Load.Key, [new RefusalLine(saleKey, quantity)], RefusalDestination.Rebilling, null,
                "Recusa por umidade"), User);

    // ─── Recusa de carga (ShipmentLoadsRefuseService) ───

    [Fact]
    public async Task Sapb1_load_refusal_beyond_the_live_fiscal_return_is_refused()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        var e = await Assert.ThrowsAsync<DefaultException>(() => RefuseAsync(s, sale.Key, 24_000m, "SAPB1"));

        Assert.Equal(Message(sale), e.Message);
        Assert.Equal(0, await PhysicalReturnsAsync(s));
    }

    [Fact]
    public async Task Sapb1_load_refusal_within_the_live_fiscal_return_is_accepted()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        await RefuseAsync(s, sale.Key, 21_000m, "SAPB1");

        Assert.Equal(1, await PhysicalReturnsAsync(s));
    }

    [Fact]
    public async Task Sapb1_load_refusal_ignores_a_cancelled_fiscal_return()
    {
        var (s, sale, _) = await SeedAsync("SAPB1", InvoiceStatus.Cancelled);

        await RefuseAsync(s, sale.Key, 30_000m, "SAPB1");

        Assert.Equal(1, await PhysicalReturnsAsync(s));
    }

    [Fact]
    public async Task Standalone_load_refusal_is_unchanged()
    {
        var (s, sale, _) = await SeedAsync("STANDALONE");

        await RefuseAsync(s, sale.Key, 24_000m, "STANDALONE");

        Assert.Equal(1, await PhysicalReturnsAsync(s));
    }

    // ─── Documentos recusáveis (o que o diálogo oferece) ───

    private static async Task<decimal> RefusableAsync(NfeLoadRefusalScenario s, string erp)
    {
        var db = TestDb.CreateUnitOfWork(s.DatabaseName);
        var documents = await new ShipmentLoadsRefusableDocumentsService(db, NfeLoadRefusalTestSeed.FiscalReturnGuard(db, erp))
            .ExecuteAsync(s.Load.Key);
        return Assert.Single(documents).RefusableQuantity;
    }

    [Fact]
    public async Task Sapb1_refusable_documents_offer_what_the_guard_accepts()
    {
        var (s, _, _) = await SeedAsync("SAPB1");

        Assert.Equal(21_000m, await RefusableAsync(s, "SAPB1"));
    }

    [Fact]
    public async Task Sapb1_refusable_documents_ignore_a_cancelled_fiscal_return()
    {
        var (s, _, _) = await SeedAsync("SAPB1", InvoiceStatus.Cancelled);

        Assert.Equal(30_000m, await RefusableAsync(s, "SAPB1"));
    }

    [Fact]
    public async Task Standalone_refusable_documents_are_unchanged()
    {
        var (s, _, _) = await SeedAsync("STANDALONE");

        Assert.Equal(30_000m, await RefusableAsync(s, "STANDALONE"));
    }

    // ─── "Confirmar" de uma devolução Pendente (SalesInvoicesConfirmService): a última linha de defesa ───

    private static async Task ConfirmPendingReturnAsync(NfeLoadRefusalScenario s, Guid saleKey, decimal quantity, string erp)
    {
        var db = TestDb.CreateUnitOfWork(s.DatabaseName);
        var returnKey = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(db, saleKey, quantity, erp);
        await NfeLoadRefusalTestSeed.ConfirmService(TestDb.CreateUnitOfWork(s.DatabaseName), erp: erp)
            .ExecuteAsync(returnKey, User);
    }

    private static Task<int> ConfirmedReturnsAsync(NfeLoadRefusalScenario s) =>
        TestDb.CreateUnitOfWork(s.DatabaseName).Context.SalesInvoices.AsNoTracking()
            .CountAsync(i => i.InvoiceType == SalesInvoiceType.Return && i.InvoiceStatus == InvoiceStatus.Confirmed);

    [Fact]
    public async Task Sapb1_confirming_a_return_beyond_the_live_fiscal_return_is_refused()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        var e = await Assert.ThrowsAsync<DefaultException>(() => ConfirmPendingReturnAsync(s, sale.Key, 24_000m, "SAPB1"));

        Assert.Equal(Message(sale), e.Message);
        Assert.Equal(0, await ConfirmedReturnsAsync(s));
    }

    [Fact]
    public async Task Sapb1_confirming_a_return_within_the_live_fiscal_return_is_accepted()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        await ConfirmPendingReturnAsync(s, sale.Key, 21_000m, "SAPB1");

        Assert.Equal(1, await ConfirmedReturnsAsync(s));
    }

    [Fact]
    public async Task Sapb1_confirming_a_return_ignores_a_cancelled_fiscal_return()
    {
        var (s, sale, _) = await SeedAsync("SAPB1", InvoiceStatus.Cancelled);

        await ConfirmPendingReturnAsync(s, sale.Key, 30_000m, "SAPB1");

        Assert.Equal(1, await ConfirmedReturnsAsync(s));
    }

    [Fact]
    public async Task Standalone_confirming_a_return_is_unchanged()
    {
        var (s, sale, _) = await SeedAsync("STANDALONE");

        await ConfirmPendingReturnAsync(s, sale.Key, 24_000m, "STANDALONE");

        Assert.Equal(1, await ConfirmedReturnsAsync(s));
    }

    /// <summary>Duas devoluções fiscais vivas na linha: a mensagem cita as duas.</summary>
    [Fact]
    public async Task Sapb1_message_lists_every_live_fiscal_return()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");
        var db = TestDb.CreateUnitOfWork(s.DatabaseName);
        var second = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = sale.CardCode, InvoiceType = SalesInvoiceType.FiscalReturn,
            InvoiceStatus = InvoiceStatus.Confirmed, InvoiceNumber = "000009002", InvoiceDate = sale.InvoiceDate,
            SalesInvoiceOriginKey = sale.Key, IsNfeReturn = true,
        };
        second.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1_000m, UnitPrice = 2m,
            SalesInvoiceItemOriginKey = sale.Items.Single().Key,
        });
        db.Context.SalesInvoices.Add(second);
        await db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => RefuseAsync(s, sale.Key, 21_000m, "SAPB1"));

        Assert.Equal($"A NF {sale.TaxDocumentNumber} tem devoluções fiscais {FiscalReturnNumber} de 9.000,000 KG, " +
                     "000009002 de 1.000,000 KG: cancele-as antes de devolver esta quantidade.", e.Message);
    }

    // ─── Follow-up D-P4-1: duas devoluções físicas da mesma linha ao mesmo tempo ───

    /// <summary>Trava que falha como o SQL Server falharia (impasse, tempo da trava esgotado, outro erro).</summary>
    private sealed class FailingLineLock(Func<Exception> failure) : IFiscalAdjustmentLineLock
    {
        public Task LockAsync(Guid salesInvoiceItemKey, CancellationToken ct = default) => throw failure();
        public Task LockAccessKeyAsync(string accessKey, CancellationToken ct = default) => Task.CompletedTask;

        public Task LockCustomerNumberAsync(string cardCode, string number, string series, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private static Microsoft.Data.SqlClient.SqlException Sql(int number) =>
        SiagroB1.Application.Tests.FiscalStock.FiscalStockPeriodsServiceTests.FakeSqlException(number);

    /// <summary>
    /// A vítima do impasse chega crua (leitura), embrulhada pelo EF como falha transitória (o texto em inglês que a recusa
    /// mostrava) ou numa DbUpdateException.
    /// </summary>
    private static Exception DeadlockChain(string chain) => chain switch
    {
        "raw" => Sql(1205),
        "transient" => new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure. Consider enabling transient error " +
            "resiliency by adding 'EnableRetryOnFailure' to the 'UseSqlServer' call.", Sql(1205)),
        _ => new DbUpdateException("save", Sql(1205)),
    };

    public static TheoryData<string> DeadlockChains => new() { "raw", "transient", "DbUpdateException" };

    private static async Task ConfirmPendingReturnAsync(NfeLoadRefusalScenario s, Guid saleKey, decimal quantity,
        IFiscalAdjustmentLineLock lineLock)
    {
        var db = TestDb.CreateUnitOfWork(s.DatabaseName);
        var returnKey = await NfeLoadRefusalTestSeed.CreatePendingTrackedReturnAsync(db, saleKey, quantity, "SAPB1");
        await NfeLoadRefusalTestSeed.ConfirmService(TestDb.CreateUnitOfWork(s.DatabaseName), erp: "SAPB1", lineLock: lineLock)
            .ExecuteAsync(returnKey, User);
    }

    [Theory]
    [MemberData(nameof(DeadlockChains))]
    public async Task Sapb1_deadlock_victim_confirming_a_return_gets_the_neutral_message_and_nothing_is_written(string chain)
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            ConfirmPendingReturnAsync(s, sale.Key, 1_000m, new FailingLineLock(() => DeadlockChain(chain))));

        Assert.Equal(PhysicalReturnFiscalGuard.BusyMessage, e.Message);
        Assert.Equal("Outra operação está em andamento nesta NF. Tente de novo em instantes.", e.Message);
        Assert.Equal(0, await ConfirmedReturnsAsync(s));
    }

    /// <summary>
    /// O caminho do defeito: a recusa de carga, com a vítima embrulhada pelo EF. A devolução já foi inserida quando a guarda
    /// trava (Deferred, dentro da transação da recusa): "nada gravado" é a recusa desfazer a transação dela — o InMemory não
    /// desfaz, então vale o protocolo.
    /// </summary>
    [Fact]
    public async Task Sapb1_deadlock_victim_refusing_a_load_gets_the_neutral_message_and_rolls_back()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");
        var db = TestDb.CreateUnitOfWork(s.DatabaseName);
        var transaction = new SiagroB1.Application.Tests.ShipmentLoads.SapDraftBillingScenario.RecordingUnitOfWork(db);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            NfeLoadRefusalTestSeed.RefuseService(db, "SAPB1", transaction: transaction,
                    lineLock: new FailingLineLock(() => DeadlockChain("transient")))
                .ExecuteAsync(new RefusalRequest(s.Load.Key, [new RefusalLine(sale.Key, 1_000m)],
                    RefusalDestination.Rebilling, null, "Recusa por umidade"), User));

        Assert.Equal(PhysicalReturnFiscalGuard.BusyMessage, e.Message);
        Assert.Equal(["Begin", "Rollback"], transaction.Log);
    }

    [Fact]
    public async Task Sapb1_other_sql_error_confirming_a_return_surfaces_unchanged()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        var e = await Assert.ThrowsAsync<DbUpdateException>(() =>
            ConfirmPendingReturnAsync(s, sale.Key, 1_000m, new FailingLineLock(() => new DbUpdateException("save", Sql(547)))));

        Assert.Equal(547, Assert.IsType<Microsoft.Data.SqlClient.SqlException>(e.InnerException).Number);
        Assert.Equal(0, await ConfirmedReturnsAsync(s));
    }

    /// <summary>Trava da linha esgotada: a devolução física mostra o texto neutro, não o da emissão do ajuste fiscal.</summary>
    [Fact]
    public async Task Sapb1_line_lock_busy_confirming_a_return_gets_the_neutral_message()
    {
        var (s, sale, _) = await SeedAsync("SAPB1");

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            ConfirmPendingReturnAsync(s, sale.Key, 1_000m, new FailingLineLock(() => new FiscalAdjustmentLineBusyException())));

        Assert.Equal(PhysicalReturnFiscalGuard.BusyMessage, e.Message);
        Assert.Equal(0, await ConfirmedReturnsAsync(s));
    }
}
