using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Regras do esboço da nota no SAP (GAC-1226 parte B, B9): conferência do total, resultado desconhecido (timeout)
/// sem duplicar esboço, apagar o esboço e o registro de pedidos gravado fora da transação de negócio.
/// </summary>
public class SapSalesInvoiceDraftServiceTests : IDisposable
{
    private const string TotalMismatchStart = "O total calculado pelo SAP (";
    private const string Timeout = "O SAP não respondeu a tempo e nenhum esboço foi criado. Tente faturar de novo.";

    private readonly SapDraftBillingScenario _s = new();

    public void Dispose() => _s.Dispose();

    [Fact]
    public void New_reference_is_twelve_upper_case_hex_characters_and_unique()
    {
        var references = Enumerable.Range(0, 200).Select(_ => SapDocumentRequestLog.NewReference()).ToList();

        Assert.All(references, r => Assert.Matches("^[0-9A-F]{12}$", r));
        Assert.Equal(references.Count, references.Distinct().Count());
    }

    /// <summary>40.000 kg: a tolerância do arredondamento do preço é 0,01 + 0,000001 × 40.000 = R$ 0,05; 6 centavos recusa.</summary>
    [Fact]
    public async Task Total_differing_beyond_the_rounding_tolerance_deletes_the_draft_and_refuses()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total + 0.06m);
        var invoice = _s.Invoice();

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing().ExecuteAsync(invoice, "tester"));

        var expected = string.Format(
            "O total calculado pelo SAP ({0:C2}) difere do total do documento ({1:C2}). Faturamento não realizado.",
            SapDraftBillingScenario.Total + 0.06m, SapDraftBillingScenario.Total);
        Assert.Equal(expected, e.Message);
        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(["Begin", "Rollback"], _s.Recorder!.Log);
        Assert.Null(invoice.SapDraftEntry);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.StartsWith(TotalMismatchStart, request.LastError);
    }

    [Fact]
    public async Task Total_mismatch_whose_delete_fails_leaves_the_draft_for_the_orphan_cleaner()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total + 5m);
        _s.Sap.FailDeleteWith = new SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing().ExecuteAsync(_s.Invoice(), "tester"));

        Assert.StartsWith(TotalMismatchStart, e.Message);
        Assert.Equal(["Begin", "Rollback"], _s.Recorder!.Log);

        // O esboço existe no SAP e o documento não: pedido criado com sucesso, com o esboço — candidato da limpeza.
        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, request.SapDraftEntry);
        Assert.StartsWith(TotalMismatchStart, request.LastError);
    }

    [Fact]
    public async Task Total_differing_by_one_cent_is_accepted()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total - 0.01m);

        await _s.Billing().ExecuteAsync(_s.Invoice(), "tester");

        var saved = await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(SapDraftBillingScenario.DraftEntry, saved.SapDraftEntry);
        Assert.Empty(_s.Sap.DeletedDrafts);
        Assert.Equal(["Begin", "Commit"], _s.Recorder!.Log);
    }

    [Fact]
    public async Task Timeout_creating_the_draft_adopts_the_one_found_by_reference()
    {
        await _s.SeedAsync();
        _s.Sap.FailCreateWith = new SapResultUnknownException("timeout");
        _s.Sap.DraftByReference = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);

        await _s.Billing().ExecuteAsync(_s.Invoice(), "tester");

        var saved = await _s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync();
        Assert.Equal(SapDraftBillingScenario.DraftEntry, saved.SapDraftEntry);
        Assert.Equal("5502", saved.Items.Single().Cfop);
        Assert.Equal(1, _s.Sap.CreateAttempts);
        Assert.Equal(["Begin", "Commit"], _s.Recorder!.Log);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, request.SapDraftEntry);
    }

    [Fact]
    public async Task Timeout_without_a_draft_in_sap_refuses_billing()
    {
        await _s.SeedAsync();
        _s.Sap.FailCreateWith = new SapResultUnknownException("timeout");
        var invoice = _s.Invoice();

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing().ExecuteAsync(invoice, "tester"));

        Assert.Equal(Timeout, e.Message);
        Assert.Equal(1, _s.Sap.CreateAttempts);
        Assert.Equal(["Begin", "Rollback"], _s.Recorder!.Log);
        Assert.Null(invoice.SapDraftEntry);

        // Um POST lento ainda pode criar o esboço depois da busca: o pedido fica Unknown, com a referência.
        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Unknown, request.Status);
        Assert.Null(request.SapDraftEntry);
        Assert.Equal(Timeout, request.LastError);
    }

    [Fact]
    public async Task Timeout_whose_lookup_also_fails_refuses_billing_and_leaves_the_request_unknown()
    {
        await _s.SeedAsync();
        _s.Sap.FailCreateWith = new SapResultUnknownException("timeout");
        _s.Sap.FailFindDraftWith = new SapResultUnknownException("timeout de novo");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing().ExecuteAsync(_s.Invoice(), "tester"));

        Assert.Equal(Timeout, e.Message);
        Assert.Equal(["Begin", "Rollback"], _s.Recorder!.Log);
        Assert.Equal(SapRequestStatus.Unknown, Assert.Single(await _s.RequestsAsync()).Status);
    }

    [Fact]
    public async Task Invoice_that_already_has_a_draft_is_not_sent_again()
    {
        await _s.SeedAsync();
        var invoice = _s.Invoice();
        invoice.SapDraftEntry = 99;

        await _s.DraftService(_s.Db).CreateAsync(invoice, "tester");

        Assert.Equal(0, _s.Sap.CreateAttempts);
        Assert.Empty(await _s.RequestsAsync());
    }

    [Fact]
    public async Task Compensate_without_a_draft_created_in_this_call_deletes_nothing()
    {
        // Documento já com esboço de antes (ex.: confirmado de novo sem criar): a compensação não pode apagá-lo.
        await _s.SeedAsync();
        var invoice = _s.Invoice();
        invoice.SapDraftEntry = 99;

        await _s.DraftService(_s.Db).CompensateAsync(invoice, "tester");

        Assert.Empty(_s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Deleting_the_draft_clears_the_entry_and_records_the_request()
    {
        await _s.SeedAsync();
        var invoice = _s.Invoice();
        invoice.SapDraftEntry = SapDraftBillingScenario.DraftEntry;
        _s.Db.Context.SalesInvoices.Add(invoice);
        await _s.Db.SaveChangesAsync();

        await _s.DraftService(_s.Db).DeleteAsync(invoice, "tester");

        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Null((await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync()).SapDraftEntry);
        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestOperation.DeleteDraft, request.Operation);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, request.SapDraftEntry);
    }

    [Fact]
    public async Task Sap_failure_deleting_the_draft_is_raised_and_keeps_the_entry()
    {
        await _s.SeedAsync();
        var invoice = _s.Invoice();
        invoice.SapDraftEntry = SapDraftBillingScenario.DraftEntry;
        _s.Sap.FailDeleteWith = new DefaultException("O SAP recusou: bloqueado");

        var e = await Assert.ThrowsAsync<DefaultException>(() => _s.DraftService(_s.Db).DeleteAsync(invoice, "tester"));

        Assert.Equal("O SAP recusou: bloqueado", e.Message);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, invoice.SapDraftEntry);
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await _s.RequestsAsync()).Status);
    }

    [Fact]
    public async Task Request_row_is_written_through_another_scope_with_the_same_company()
    {
        var dbDefault = "req-default-" + Guid.NewGuid();
        var dbB = "req-b-" + Guid.NewGuid();
        var companyB = new CompanyInfo("0002", "B", dbB);

        // Fiação igual à do Program: o AppDbContext do escopo abre o banco da empresa do escopo. Escopo novo sem
        // empresa cai no padrão (0001) — se o registro não repetisse a empresa, o pedido iria para o banco errado.
        var services = new ServiceCollection();
        services.AddSingleton<ICompanyCatalog>(new FakeCompanyCatalog(new CompanyInfo("0001", "A", dbDefault), companyB));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext("0001", dbDefault));
        services.AddDbContext<AppDbContext>((sp, o) => o
            .UseInMemoryDatabase(sp.GetRequiredService<ICompanyContext>().ConnectionString)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        await using var provider = services.BuildServiceProvider();

        var requestCompany = new FakeCompanyContext("0002", dbB);
        var log = new SapDocumentRequestLog(provider.GetRequiredService<IServiceScopeFactory>(), requestCompany);

        // Contexto do "negócio", com transação aberta e nunca confirmada: o pedido não depende dela.
        await using var business = new AppDbContext(TestDb.Options(dbB));
        await using var transaction = await business.Database.BeginTransactionAsync();

        var documentKey = Guid.NewGuid();
        var requestKey = await log.OpenAsync(documentKey, SapRequestOperation.CreateDraft, "ABCDEF012345", "tester");
        await log.CloseAsync(requestKey, SapRequestStatus.Succeeded, draftEntry: 131416);

        // O contexto do negócio não rastreia o pedido: ele foi gravado por outro DbContext.
        Assert.Empty(business.ChangeTracker.Entries());

        await using (var inB = new AppDbContext(TestDb.Options(dbB)))
        {
            var row = Assert.Single(await inB.SapDocumentRequests.AsNoTracking().ToListAsync());
            Assert.Equal(requestKey, row.Key);
            Assert.Equal(documentKey, row.DocumentKey);
            Assert.Equal("ABCDEF012345", row.Reference);
            Assert.Equal(SapRequestStatus.Succeeded, row.Status);
            Assert.Equal(131416, row.SapDraftEntry);
            Assert.NotNull(row.UpdatedAt);
        }

        await using (var inDefault = new AppDbContext(TestDb.Options(dbDefault)))
            Assert.Empty(await inDefault.SapDocumentRequests.ToListAsync());

        Assert.Equal("ABCDEF012345", await log.FindDraftReferenceAsync(documentKey, 131416));
        Assert.Null(await log.FindDraftReferenceAsync(documentKey, 1));
        Assert.Equal(requestKey, (await log.LastAsync(documentKey, SapRequestOperation.CreateDraft))!.Key);
        Assert.Null(await log.LastAsync(documentKey, SapRequestOperation.DeleteDraft));
    }

    // --- Rodada 3 (conferência real de 21/12/2026, P1) ---

    /// <summary>
    /// Caso real: 80.000 kg × 1,98333333 = 158.666,67 no Siagro; o SAP grava o preço com 6 casas e calcula 158.666,64. A
    /// tolerância cresce com a quantidade (0,01 + 0,000001 × 80.000 = 0,09): o faturamento passa.
    /// </summary>
    [Fact]
    public async Task Large_note_rounded_by_sap_to_six_price_decimals_is_accepted()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(158_666.64m);
        var invoice = _s.Invoice();
        var item = invoice.Items.Single();
        item.Quantity = 80_000m;
        item.UnitPrice = 1.98333333m;
        Assert.Equal(158_666.67m, invoice.GrandTotal);

        await _s.Billing().ExecuteAsync(invoice, "tester");

        Assert.Equal(SapDraftBillingScenario.DraftEntry, invoice.SapDraftEntry);
        Assert.Empty(_s.Sap.DeletedDrafts);
    }

    /// <summary>A trava continua pegando diferença de verdade: R$ 1,00 numa nota de 40.000 kg (teto R$ 0,05) recusa; 0,05 passa.</summary>
    [Theory]
    [InlineData(-0.05, true)]
    [InlineData(1.00, false)]
    public async Task Forty_tonnes_tolerate_five_cents_and_refuse_one_real(double difference, bool accepted)
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total + (decimal)difference);
        var invoice = _s.Invoice();

        if (accepted)
        {
            await _s.Billing().ExecuteAsync(invoice, "tester");
            Assert.Equal(SapDraftBillingScenario.DraftEntry, invoice.SapDraftEntry);
        }
        else
        {
            var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing().ExecuteAsync(invoice, "tester"));
            Assert.StartsWith(TotalMismatchStart, e.Message);
        }
    }
}
