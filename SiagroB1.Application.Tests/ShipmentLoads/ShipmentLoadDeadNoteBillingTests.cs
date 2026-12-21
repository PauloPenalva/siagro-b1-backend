using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// GAC-1226 §5.3/§8: enquanto a carga tiver documento vivo cuja nota foi cancelada no SAP e o Siagro não conseguiu
/// cancelar (<c>SapNoteCancelledAt</c>), nenhum faturamento da carga passa — antecipado ou pelo saldo físico. A próxima NF
/// emitida limpa o aviso da carga, só quando o faturamento grava. Cobertura desligada: nada disso.
/// </summary>
public class ShipmentLoadDeadNoteBillingTests
{
    private const string Refusal =
        "A NF 198300 foi cancelada no SAP, mas o documento DS000009 ainda não pôde ser cancelado: O documento DS000009 " +
        "possui baixa financeira (título FN000001). Cancelamento não permitido. Resolva antes de emitir outra.";

    private static async Task DeadNoteAsync(AdvanceBillingScenario s)
    {
        var db = s.NewDb();
        db.Context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = AdvanceBillingScenario.CardCode, BranchCode = "01", ShipmentLoadKey = s.Load.Key,
            InvoiceNumber = "DS000009", TaxDocumentNumber = "198300", InvoiceType = SalesInvoiceType.Normal,
            InvoiceStatus = InvoiceStatus.Confirmed, InvoiceDate = new DateTime(2026, 12, 16), TaxDocumentKind = TaxDocumentKind.Nfe,
            SapCancelPending = true,
            SapCancelPendingReason = "O documento DS000009 possui baixa financeira (título FN000001). Cancelamento não permitido.",
            SapNoteCancelledAt = new DateTime(2026, 12, 17, 9, 0, 0),
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Advance_billing_is_refused_while_a_dead_note_is_pending()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await DeadNoteAsync(s);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(10_000m));

        Assert.Equal(Refusal, e.Message);
    }

    [Fact]
    public async Task Physical_balance_billing_is_refused_too()
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: false);
        await s.ShipAsync(30_000m);
        await DeadNoteAsync(s);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(10_000m));

        Assert.Equal(Refusal, e.Message);
    }

    [Fact]
    public async Task Cancelled_dead_note_no_longer_refuses()
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: false);
        await s.ShipAsync(30_000m);
        await DeadNoteAsync(s);
        await s.ChangeAsync((c, _) => c.SalesInvoices.Single(i => i.InvoiceNumber == "DS000009").InvoiceStatus = InvoiceStatus.Cancelled);

        await s.BillAsync(10_000m);
    }

    [Theory]
    [InlineData(false, "SAPB1")]
    [InlineData(true, "STANDALONE")]
    public async Task Without_the_coverage_the_mark_does_not_refuse(bool coverageEnabled, string erp)
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: false, coverageEnabled: coverageEnabled, erp: erp);
        await s.ShipAsync(30_000m);
        await DeadNoteAsync(s);

        await s.BillAsync(10_000m);
    }

    [Fact]
    public async Task A_new_note_clears_the_alert()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ChangeAsync((_, l) => { l.FiscalAlert = "A NF 198300 foi cancelada no SAP."; l.FiscalAlertAt = DateTime.Now; });

        await s.BillAsync(40_000m);

        var load = await s.LoadAsync();
        Assert.Null(load.FiscalAlert);
        Assert.Null(load.FiscalAlertAt);
    }

    [Fact]
    public async Task A_new_note_by_the_physical_balance_clears_the_alert()
    {
        var s = await AdvanceBillingScenario.CreateAsync(advanceEnabled: false);
        await s.ShipAsync(30_000m);
        await s.ChangeAsync((_, l) => { l.FiscalAlert = "A NF 198300 foi cancelada no SAP."; l.FiscalAlertAt = DateTime.Now; });

        await s.BillAsync(10_000m);

        Assert.Null((await s.LoadAsync()).FiscalAlert);
    }

    [Fact]
    public async Task Refused_billing_keeps_the_alert()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ChangeAsync((_, l) => { l.FiscalAlert = "aviso"; l.FiscalAlertAt = DateTime.Now; });

        await Assert.ThrowsAnyAsync<Exception>(() => s.BillAsync(50_000m));

        Assert.Equal("aviso", (await s.LoadAsync()).FiscalAlert);
    }

    /// <summary>
    /// Falha DEPOIS da limpeza (o esboço no ERP recusa): o aviso só some se o faturamento gravar. O InMemory ignora
    /// transação — o rollback não desfaz o SaveChanges já feito, e nem <c>Database.CurrentTransaction</c> aparece —, então o
    /// teste prova pela unidade de trabalho a ordem que o SQL Server desfaz: Begin, a limpeza num SaveChanges, o esboço que
    /// falha e o Rollback, sem Commit.
    /// </summary>
    [Fact]
    public async Task Billing_failing_after_the_clear_rolls_it_back_inside_the_transaction()
    {
        var s = await AdvanceBillingScenario.CreateAsync();
        await s.ChangeAsync((_, l) => { l.FiscalAlert = "aviso"; l.FiscalAlertAt = DateTime.Now; });
        var log = new List<string>();
        var db = s.NewDb(new AlertClearRecorder(log));

        await Assert.ThrowsAsync<ApplicationException>(() =>
            s.Billing(db, new ThrowingDraft(log), new RecordingUnitOfWork(db, log)).ExecuteAsync(s.Invoice(40_000m), "tester"));

        Assert.Equal(["Begin", "Clear", "Draft", "Rollback"], log);
    }

    /// <summary>Anota a gravação que tira o aviso da carga.</summary>
    private sealed class AlertClearRecorder(List<string> log) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ShipmentLoad>().Any(e =>
                    e.State == EntityState.Modified && e.Property(l => l.FiscalAlert).IsModified && e.Entity.FiscalAlert is null))
                log.Add("Clear");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class RecordingUnitOfWork(UnitOfWork inner, List<string> log) : IUnitOfWork
    {
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() { log.Add("Begin"); return inner.BeginTransactionAsync(); }
        public Task CommitAsync() { log.Add("Commit"); return inner.CommitAsync(); }
        public Task RollbackAsync() { log.Add("Rollback"); return inner.RollbackAsync(); }
        public Task SaveChangesAsync() => inner.SaveChangesAsync();
    }

    private sealed class ThrowingDraft(List<string> log) : ISalesInvoiceErpDraft
    {
        public Task CreateAsync(SalesInvoice invoice, string userName)
        {
            log.Add("Draft");
            throw new InvalidOperationException("Service Layer fora do ar (simulado).");
        }

        public Task DeleteAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;

        public Task CompensateAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
    }
}
