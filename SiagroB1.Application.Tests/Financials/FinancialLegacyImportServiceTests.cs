using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.Financials.LegacyImport;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.LegacyImport;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Financials;

public class FinancialLegacyImportServiceTests
{
    private readonly IUnitOfWork _db = TestDb.CreateUnitOfWork();

    private FinancialLegacyImportService Service(bool enabled = true) => new(_db,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Migration:LegacyImportEnabled"] = enabled ? "true" : "false"
        }).Build());

    private async Task SeedAsync()
    {
        _db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "Matriz", ShortName = "MTZ", TaxId = "1" });
        _db.Context.BusinessPartners.Add(new BusinessPartner { CardCode = "F0001", CardName = "Fornecedor" });
        _db.Context.FinancialAccounts.Add(new FinancialAccount { Code = "BCO1", Name = "Banco", Type = FinancialAccountType.Bank });
        await _db.Context.SaveChangesAsync();
    }

    private static LegacyTitleImportDto Title(string code = "LEG-CP-1", decimal amount = 100m, string card = "F0001",
        params LegacyAllocationDto[] settlements) => new()
    {
        Code = code, Direction = FinancialDirection.Payable, CardCode = card, BranchCode = "01",
        DocumentDate = new DateTime(2024, 3, 10), DueDate = new DateTime(2024, 4, 10), NetAmount = amount,
        Settlements = settlements.ToList()
    };

    private static LegacyAllocationDto Alloc(decimal amount, string reference, string? account = "BCO1") => new()
    {
        Date = new DateTime(2024, 4, 10), FinancialAccountCode = account, Amount = amount, Reference = reference
    };

    [Fact]
    public async Task Creates_title_and_settlement_and_recalculates_status()
    {
        await SeedAsync();
        var result = await Service().ImportAsync([Title(settlements: Alloc(100m, "B1"))]);

        Assert.Equal(1, result.Created);
        var doc = await _db.Context.FinancialDocuments.SingleAsync();
        Assert.Equal(FinancialDocumentStatus.Settled, doc.Status);
        Assert.Equal(100m, doc.SettledAmount);
        Assert.Equal(FinancialDocumentOrigin.Manual, doc.OriginType);
        Assert.Equal(FinancialDocumentNature.Firm, doc.Nature);
        var s = await _db.Context.FinancialSettlements.SingleAsync();
        Assert.Equal(FinancialSettlementOrigin.Manual, s.Origin);
        Assert.Equal("B1", s.DocumentReference);
    }

    [Fact]
    public async Task Settlement_greater_than_title_becomes_settled_without_exception()
    {
        await SeedAsync();
        var result = await Service().ImportAsync([Title(settlements: Alloc(130m, "B1"))]);

        Assert.Empty(result.Errors);
        var doc = await _db.Context.FinancialDocuments.SingleAsync();
        Assert.Equal(FinancialDocumentStatus.Settled, doc.Status);
        Assert.Equal(130m, doc.SettledAmount);
    }

    [Fact]
    public async Task Due_date_before_issue_date_is_accepted()
    {
        await SeedAsync();
        var title = Title();
        title.DueDate = title.DocumentDate.AddDays(-5);

        var result = await Service().ImportAsync([title]);

        Assert.Equal(1, result.Created);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task Reimporting_same_batch_does_not_duplicate()
    {
        await SeedAsync();
        var batch = new[] { Title("LEG-CP-1", settlements: Alloc(100m, "B1")), Title("LEG-CP-2") };
        await Service().ImportAsync(batch);

        var second = await Service().ImportAsync(batch);

        Assert.Equal(0, second.Created);
        Assert.Equal(2, second.Skipped);
        Assert.Equal(0, second.SettlementsCreated);
        Assert.Equal(2, await _db.Context.FinancialDocuments.CountAsync());
        Assert.Equal(1, await _db.Context.FinancialSettlements.CountAsync());
    }

    [Fact]
    public async Task New_settlement_of_already_imported_title_is_added()
    {
        await SeedAsync();
        await Service().ImportAsync([Title(settlements: Alloc(40m, "B1"))]);

        var second = await Service().ImportAsync([Title(settlements: [Alloc(40m, "B1"), Alloc(60m, "B2")])]);

        Assert.Equal(1, second.Skipped);
        Assert.Equal(1, second.SettlementsCreated);
        Assert.Equal(2, await _db.Context.FinancialSettlements.CountAsync());
        var doc = await _db.Context.FinancialDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(100m, doc.SettledAmount);
        Assert.Equal(FinancialDocumentStatus.Settled, doc.Status);
    }

    [Fact]
    public async Task History_above_500_chars_is_truncated()
    {
        await SeedAsync();
        var title = Title();
        title.Comments = new string('x', 800);

        await Service().ImportAsync([title]);

        Assert.Equal(500, (await _db.Context.FinancialDocuments.SingleAsync()).Comments!.Length);
    }

    [Fact]
    public async Task Throws_when_disabled_by_configuration()
    {
        await SeedAsync();
        await Assert.ThrowsAsync<DefaultException>(() => Service(enabled: false).ImportAsync([Title()]));
        Assert.Empty(await _db.Context.FinancialDocuments.ToListAsync());
    }

    [Fact]
    public async Task Does_not_generate_accounting_entries()
    {
        await SeedAsync();
        await Service().ImportAsync([Title(settlements: Alloc(100m, "B1"))]);

        Assert.Empty(await _db.Context.JournalEntries.ToListAsync());
        Assert.Empty(await _db.Context.JournalEntryLines.ToListAsync());
    }

    [Fact]
    public async Task Invalid_item_goes_to_errors_and_does_not_abort_batch()
    {
        await SeedAsync();
        var result = await Service().ImportAsync([
            Title("LEG-CP-1"), Title("LEG-CP-2", card: "NAOEXISTE"), Title("LEG-CP-3")]);

        Assert.Equal(2, result.Created);
        var error = Assert.Single(result.Errors);
        Assert.Equal("LEG-CP-2", error.Code);
        Assert.Equal(2, await _db.Context.FinancialDocuments.CountAsync());
    }

    [Fact]
    public async Task Missing_account_falls_back_to_legacy_account()
    {
        await SeedAsync();
        await Service().ImportAsync([Title(settlements: [Alloc(50m, "B1", "XYZ"), Alloc(50m, "B2", null)])]);

        var settlements = await _db.Context.FinancialSettlements.ToListAsync();
        Assert.All(settlements, s => Assert.Equal("LEGADO", s.FinancialAccountCode));
        Assert.True(await _db.Context.FinancialAccounts.AnyAsync(x => x.Code == "LEGADO"));
    }

    [Fact]
    public async Task Batch_above_limit_is_refused()
    {
        await SeedAsync();
        var batch = Enumerable.Range(1, 501).Select(i => Title($"LEG-CP-{i}")).ToList();
        await Assert.ThrowsAsync<DefaultException>(() => Service().ImportAsync(batch));
    }

    /// <summary>Simula falha do banco no SaveChanges de um título específico, DEPOIS de ele já estar no contexto.</summary>
    private sealed class FailOnCodeInterceptor(string code) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<FinancialDocument>()
                .Any(e => e.State == EntityState.Added && e.Entity.Code == code))
                throw new DbUpdateException("falha simulada");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Failure_after_document_is_added_leaves_nothing_of_that_item_and_keeps_neighbors()
    {
        // InMemory ignora transações; a atomicidade vem de UM SaveChanges por item (título + baixas + saldo) e do
        // ChangeTracker.Clear() no erro. A falha injetada acontece com o título e a baixa já no contexto.
        var db = TestDb.CreateUnitOfWork(new FailOnCodeInterceptor("LEG-CP-2"));
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "Matriz", ShortName = "MTZ", TaxId = "1" });
        db.Context.BusinessPartners.Add(new BusinessPartner { CardCode = "F0001", CardName = "Fornecedor" });
        await db.Context.SaveChangesAsync();
        var service = new FinancialLegacyImportService(db, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Migration:LegacyImportEnabled"] = "true" }).Build());

        var result = await service.ImportAsync([
            Title("LEG-CP-1", settlements: Alloc(100m, "B1")),
            Title("LEG-CP-2", settlements: Alloc(100m, "B2")),
            Title("LEG-CP-3", settlements: Alloc(100m, "B3"))]);

        Assert.Equal(2, result.Created);
        Assert.Equal(2, result.SettlementsCreated);
        Assert.Equal("LEG-CP-2", Assert.Single(result.Errors).Code);
        var codes = await db.Context.FinancialDocuments.AsNoTracking().Select(x => x.Code).OrderBy(x => x).ToListAsync();
        Assert.Equal(["LEG-CP-1", "LEG-CP-3"], codes);
        Assert.DoesNotContain(await db.Context.FinancialSettlements.AsNoTracking().ToListAsync(), x => x.DocumentReference == "B2");
    }

    [Fact]
    public async Task Imports_into_an_inactive_historical_branch()
    {
        // Filiais 03/05 do Atacadão são inativas (só históricas) e recebem os títulos antigos pela carga.
        var db = TestDb.CreateUnitOfWork(new SiagroB1.Infra.Interceptors.InactiveBranchGuardInterceptor());
        db.Context.Branchs.Add(new Branch { Code = "03", BranchName = "Histórica", ShortName = "H", TaxId = "1", Inactive = true });
        db.Context.BusinessPartners.Add(new BusinessPartner { CardCode = "F0001", CardName = "Fornecedor" });
        await db.Context.SaveChangesAsync();
        var service = new FinancialLegacyImportService(db, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Migration:LegacyImportEnabled"] = "true" }).Build());

        var title = Title("LEG-CP-1", settlements: Alloc(100m, "B1"));
        title.BranchCode = "03";
        var result = await service.ImportAsync([title]);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Created);
        Assert.Equal("03", (await db.Context.FinancialDocuments.AsNoTracking().SingleAsync()).BranchCode);
    }

    [Fact]
    public async Task Long_reference_is_idempotent_on_rerun()
    {
        await SeedAsync();
        var reference = new string('r', 70);
        await Service().ImportAsync([Title(settlements: Alloc(100m, reference))]);

        var second = await Service().ImportAsync([Title(settlements: Alloc(100m, reference))]);

        Assert.Equal(0, second.SettlementsCreated);
        Assert.Equal(1, await _db.Context.FinancialSettlements.CountAsync());
    }

    [Fact]
    public async Task Duplicate_reference_inside_same_title_enters_once()
    {
        await SeedAsync();
        var result = await Service().ImportAsync([Title(settlements: [Alloc(50m, "B1"), Alloc(50m, "B1")])]);

        Assert.Equal(1, result.SettlementsCreated);
        Assert.Equal(50m, (await _db.Context.FinancialDocuments.SingleAsync()).SettledAmount);
    }

    [Fact]
    public async Task Settlement_without_reference_on_existing_title_is_counted_not_silent()
    {
        await SeedAsync();
        await Service().ImportAsync([Title(settlements: Alloc(40m, "B1"))]);

        var second = await Service().ImportAsync([Title(settlements: [Alloc(40m, "B1"), Alloc(10m, "  ")])]);

        Assert.Equal(1, second.SettlementsWithoutReference);
        Assert.Equal(0, second.SettlementsCreated);
        Assert.Equal(1, await _db.Context.FinancialSettlements.CountAsync());
    }

    [Fact]
    public async Task Settlement_without_reference_on_new_title_is_accepted()
    {
        await SeedAsync();
        var result = await Service().ImportAsync([Title(settlements: Alloc(100m, ""))]);

        Assert.Equal(1, result.SettlementsCreated);
        Assert.Equal(0, result.SettlementsWithoutReference);
    }

    [Fact]
    public async Task Negative_interest_or_discount_goes_to_errors()
    {
        await SeedAsync();
        var a = Alloc(10m, "B1");
        a.InterestAmount = -1m;
        var result = await Service().ImportAsync([Title(settlements: a)]);

        Assert.Single(result.Errors);
        Assert.Empty(await _db.Context.FinancialDocuments.ToListAsync());
    }

    [Fact]
    public async Task Tracker_is_cleared_after_each_item_and_next_item_still_works()
    {
        await SeedAsync();

        // O mesmo título duas vezes no lote: o segundo precisa reler do banco (pular e só somar a baixa nova).
        var result = await Service().ImportAsync([
            Title("LEG-CP-1", settlements: Alloc(40m, "B1")),
            Title("LEG-CP-1", settlements: [Alloc(40m, "B1"), Alloc(60m, "B2")]),
            Title("LEG-CP-2")]);

        Assert.Empty(_db.Context.ChangeTracker.Entries());
        Assert.Equal(2, result.Created);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(2, result.SettlementsCreated);
        Assert.Empty(result.Errors);
        Assert.Equal(100m, (await _db.Context.FinancialDocuments.AsNoTracking().SingleAsync(x => x.Code == "LEG-CP-1")).SettledAmount);
    }

    [Theory]
    [InlineData("1", FinancialDirection.Payable)]
    [InlineData("0", FinancialDirection.Receivable)]
    [InlineData("\"Payable\"", FinancialDirection.Payable)]
    [InlineData("\"Receivable\"", FinancialDirection.Receivable)]
    public void Direction_accepts_number_and_enum_name(string json, FinancialDirection expected)
    {
        // Mesmas opções do AddJsonOptions do Web.
        var options = new JsonSerializerOptions
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            PropertyNameCaseInsensitive = true
        };

        var batch = JsonSerializer.Deserialize<List<LegacyTitleImportDto>>(
            "[{\"code\":\"LEG-CP-1\",\"direction\":" + json + "}]", options);

        Assert.Equal(expected, Assert.Single(batch!).Direction);
    }
}
