using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Confirmar sem tomar a trava (GAC-1226 fatia 4): quem já segura nfe:{Key} confirma com as mesmas regras do Confirmar,
/// sem tomar a trava de novo (não é reentrante) e sem lançar nada no ERP.
/// </summary>
public class PurchaseInvoicesConfirmAfterNfeTests
{
    private const string ClosedMessage =
        "O estoque fiscal de 09/2026 da filial 01 está fechado. Use uma data de entrada no estoque a partir de 01/10/2026 ou peça a reabertura do mês.";

    /// <summary>ERP de teste que só conta as chamadas: nenhuma delas pode acontecer na confirmação sem trava.</summary>
    private sealed class CountingErpDocument : IPurchaseInvoiceErpDocument
    {
        public int Calls { get; private set; }

        public Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey)
        {
            Calls++;
            return Task.FromResult<IAsyncDisposable?>(null);
        }

        public Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice)
        {
            Calls++;
            return Task.FromResult(true);
        }

        public Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, bool adoptOnly = false)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName,
            bool adoptOnly = false)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task PostSavedAsync(PurchaseInvoice invoice)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure)
        {
            Calls++;
            return Task.FromResult(false);
        }

        public Task CancelAsync(PurchaseInvoice invoice, string userName)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task CancelLeftoverAsync(PurchaseInvoice invoice, string userName)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private static async Task<(UnitOfWork Db, PurchaseInvoice Invoice)> SeedAsync(bool closedMonth = false)
    {
        var db = TestDb.CreateUnitOfWork();
        if (closedMonth)
            db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
                { BranchCode = "01", Year = 2026, Month = 9, Status = FiscalStockPeriodStatus.Closed });

        var invoice = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F0001", InvoiceStatus = InvoiceStatus.Pending,
            IssueDate = closedMonth ? new DateTime(2026, 9, 10) : new DateTime(2026, 10, 10),
            PostingDate = closedMonth ? new DateTime(2026, 9, 30) : new DateTime(2026, 10, 10),
            IssuerType = DocumentIssuerType.Own, NfeStatus = NfeStatus.Authorized,
        };
        invoice.AddItem(new PurchaseInvoiceItem
            { Key = Guid.NewGuid(), ItemCode = "SOJA", Quantity = 10m, UnitPrice = 1m, MovesFiscalInventory = true });
        db.Context.PurchaseInvoices.Add(invoice);
        await db.SaveChangesAsync();

        return (db, invoice);
    }

    [Fact]
    public async Task ConfirmAfterNfe_never_takes_the_lock_nor_posts()
    {
        var (db, invoice) = await SeedAsync();
        var erp = new CountingErpDocument();

        await TaxTestServices.PurchaseConfirm(db, erpDocument: erp).ConfirmAfterNfeAsync(invoice.Key, "tester");

        Assert.Equal(0, erp.Calls);
        var saved = await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync();
        Assert.Equal((InvoiceStatus.Confirmed, "tester"), (saved.InvoiceStatus, saved.ApprovedBy));
        Assert.NotNull(saved.ApprovedAt);
    }

    [Fact]
    public async Task ExecuteAsync_still_takes_the_lock_and_asks_whether_it_posts()
    {
        var (db, invoice) = await SeedAsync();
        var erp = new CountingErpDocument();

        // PostsOnConfirmAsync devolve true no dublê, então o lançamento (EnsureCanPost/Post) também roda: 4 chamadas ao menos.
        await TaxTestServices.PurchaseConfirm(db, erpDocument: erp).ExecuteAsync(invoice.Key, "tester");

        Assert.True(erp.Calls >= 2);
    }

    [Fact]
    public async Task ConfirmAfterNfe_keeps_the_siagro_rules_for_a_closed_stock_month()
    {
        var (db, invoice) = await SeedAsync(closedMonth: true);

        var ex = await Assert.ThrowsAsync<DefaultException>(
            () => TaxTestServices.PurchaseConfirm(db).ConfirmAfterNfeAsync(invoice.Key, "tester"));

        Assert.Equal(ClosedMessage, ex.Message);
        Assert.Equal(InvoiceStatus.Pending, (await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync()).InvoiceStatus);
    }

    [Fact]
    public async Task ConfirmAfterNfe_keeps_the_siagro_rules_for_a_document_that_is_not_pending()
    {
        var (db, invoice) = await SeedAsync();
        invoice.InvoiceStatus = InvoiceStatus.Confirmed;
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(
            () => TaxTestServices.PurchaseConfirm(db).ConfirmAfterNfeAsync(invoice.Key, "tester"));

        Assert.Equal("Somente documento pendente pode ser confirmado.", ex.Message);
    }

    [Fact]
    public async Task ConfirmHeld_failure_goes_to_NfeConfirmationError()
    {
        var (db, invoice) = await SeedAsync(closedMonth: true);
        var handler = new PurchaseInvoiceNfeResultHandler(db, TaxTestServices.PurchaseConfirm(db),
            NullLogger<PurchaseInvoiceNfeResultHandler>.Instance);

        var outcome = await handler.ConfirmHeldAsync(invoice.Key, "tester");

        Assert.Equal(ClosedMessage, outcome.ConfirmationError);
        var saved = await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync();
        Assert.Equal((NfeStatus.Authorized, InvoiceStatus.Pending, ClosedMessage),
            (saved.NfeStatus, saved.InvoiceStatus, saved.NfeConfirmationError));
    }

    [Fact]
    public async Task ConfirmHeld_success_confirms_and_clears_the_error()
    {
        var (db, invoice) = await SeedAsync();
        invoice.NfeConfirmationError = "erro antigo";
        await db.SaveChangesAsync();
        var handler = new PurchaseInvoiceNfeResultHandler(db, TaxTestServices.PurchaseConfirm(db),
            NullLogger<PurchaseInvoiceNfeResultHandler>.Instance);

        await handler.ConfirmHeldAsync(invoice.Key, "tester");

        var saved = await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (string?)null), (saved.InvoiceStatus, saved.NfeConfirmationError));
    }
}
