using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Actions.PurchaseInvoices;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// GAC-1226 A2: "Confirmar e gerar contra-nota" — a NF do produtor rural confirma só no Siagro e a contra-nota nasce na
/// mesma ação, cada uma sob a própria trava do documento (nfe:{Key}, não reentrante).
/// </summary>
public class PurchaseInvoicesProducerEntryServiceTests
{
    private const string NotProducerMessage =
        "Este documento não é de produtor rural em filial que emite contra-nota.";

    private CounterNoteSapScenario _s = null!;

    private async Task SeedAsync(InvoiceStatus status = InvoiceStatus.Pending, bool coverage = true)
    {
        _s = await CounterNoteSapScenario.CreateAsync();
        var settings = await _s.Db.Context.SapIntegrationSettings.SingleAsync(x => x.Key == 1);
        settings.FiscalCoverageEnabled = true;
        settings.PurchaseCoverageEnabled = coverage;
        settings.PurchaseCoverageStartDate = new DateTime(2026, 11, 1);
        await _s.Db.SaveChangesAsync();
        await _s.UpdateProducerAsync(p => p.InvoiceStatus = status);
        _s.Base.Lock.NonReentrant = true;
    }

    private PurchaseInvoicesProducerEntryService Service()
    {
        var reader = new SapPurchaseInvoiceReader(_s.SapDb);
        var gate = TaxTestServices.IssuanceGate(_s.Db, "SAPB1");
        var rule = new SapRuralProducerNoteRule(_s.Db, gate, reader, NullLogger<SapRuralProducerNoteRule>.Instance);
        var confirm = TaxTestServices.PurchaseConfirm(_s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(),
            erpDocument: _s.Base.Service(rural: rule), issuanceGate: gate);
        return new PurchaseInvoicesProducerEntryService(_s.Db, NfeTestSeed.Config("SAPB1"), rule, confirm,
            _s.Service(reservation: _s.Base.Lock));
    }

    private Task<ProducerEntryResultDto> ExecuteAsync() => Service().ExecuteAsync(_s.ProducerKey, "ana");

    private async Task<List<PurchaseInvoice>> CounterNotesAsync()
    {
        _s.Db.Context.ChangeTracker.Clear();
        return await _s.Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items)
            .Where(i => i.ProducerInvoiceKey == _s.ProducerKey).ToListAsync();
    }

    private async Task<PurchaseCoveragePlan> AddPlanAsync()
    {
        var line = (await _s.LoadAsync(_s.ProducerKey)).Items.Single();
        var contract = new PurchaseContract
        {
            Key = Guid.NewGuid(), Code = "PC-1", CardCode = PurchaseNfeTestSeed.Supplier, ItemCode = "TRIGO",
            UnitOfMeasureCode = "KG", HarvestSeasonCode = "25/26", Status = ContractStatus.Approved, TotalVolume = 100_000m,
            FreightTerms = FreightTerms.Fob, DeliveryLocationCode = "01",
        };
        var plan = new PurchaseCoveragePlan
        {
            Key = Guid.NewGuid(), PurchaseInvoiceItemKey = line.Key!.Value, PurchaseContractKey = contract.Key,
            Quantity = 500m, Amount = 62_500m, CreatedAt = DateTime.Now, CreatedBy = "teste",
        };
        _s.Db.Context.PurchaseContracts.Add(contract);
        _s.Db.Context.PurchaseCoveragePlans.Add(plan);
        await _s.Db.SaveChangesAsync();
        _s.Db.Context.ChangeTracker.Clear();
        return plan;
    }

    private void AssertNoServiceLayerWrite()
    {
        Assert.Empty(_s.Base.Sap.CreatedDrafts);
        Assert.Empty(_s.Base.Sap.ConvertedDrafts);
        Assert.Empty(_s.Db.Context.SapDocumentRequests.AsNoTracking());
    }

    [Fact]
    public async Task Confirms_in_siagro_only_and_creates_counter_note()
    {
        await SeedAsync();
        var plan = await AddPlanAsync();

        var result = await ExecuteAsync();

        var note = Assert.Single(await CounterNotesAsync());
        Assert.Equal(new ProducerEntryResultDto(_s.ProducerKey, note.Key, null), result);
        Assert.Equal((InvoiceStatus.Pending, DocumentIssuerType.Own), (note.InvoiceStatus, note.IssuerType));
        var producer = await _s.LoadAsync(_s.ProducerKey);
        Assert.Equal((InvoiceStatus.Confirmed, "ana", (int?)null), (producer.InvoiceStatus, producer.ApprovedBy, producer.SapDocEntry));
        var link = Assert.Single(await _s.Db.Context.FiscalCoverageLinks.AsNoTracking().ToListAsync());
        Assert.Equal((note.Items.Single().Key!.Value, plan.PurchaseContractKey, 500m, 62_500m, FiscalCoverageStatus.Pending),
            (link.PurchaseInvoiceItemKey!.Value, link.PurchaseContractKey, link.Quantity, link.Amount, link.Status));
        Assert.Empty(await _s.Db.Context.PurchaseCoveragePlans.AsNoTracking().ToListAsync());
        AssertNoServiceLayerWrite();
    }

    [Fact]
    public async Task Already_confirmed_only_creates_counter_note()
    {
        await SeedAsync(InvoiceStatus.Confirmed);

        var result = await ExecuteAsync();

        var note = Assert.Single(await CounterNotesAsync());
        Assert.Equal(new ProducerEntryResultDto(_s.ProducerKey, note.Key, null), result);
        Assert.True(string.IsNullOrEmpty((await _s.LoadAsync(_s.ProducerKey)).ApprovedBy)); // não reconfirmou
        Assert.Equal([_s.ProducerKey], _s.Base.Lock.LockedKeys);
        AssertNoServiceLayerWrite();
    }

    [Fact]
    public async Task Counter_note_refusal_keeps_document_confirmed_and_reports_reason()
    {
        await SeedAsync();
        var item = await _s.SapDb.Items.SingleAsync(i => i.ItemCode == "TRIGO");
        item.InventoryUom = "SC";
        await _s.SapDb.SaveChangesAsync();

        var result = await ExecuteAsync();

        Assert.Equal(new ProducerEntryResultDto(_s.ProducerKey, null,
            "Documento confirmado. A contra-nota não foi gerada: " +
            string.Format(PurchaseInvoicesCounterNoteCreateService.SapUnitMismatchMessage, 1, "TRIGO", "KG", "SC")), result);
        Assert.Equal(InvoiceStatus.Confirmed, (await _s.LoadAsync(_s.ProducerKey)).InvoiceStatus);
        Assert.Empty(await CounterNotesAsync());
        Assert.Equal(0, _s.Base.Lock.LocksHeld);
    }

    [Fact]
    public async Task Document_with_a_live_counter_note_reports_it_without_creating_another()
    {
        await SeedAsync();
        var first = await ExecuteAsync();
        var existing = await _s.LoadAsync(first.CounterNoteKey!.Value);

        var again = await ExecuteAsync();

        Assert.Equal(new ProducerEntryResultDto(_s.ProducerKey, null,
            "Documento confirmado. A contra-nota não foi gerada: " +
            $"A escrituração já tem a contra-nota {existing.InvoiceNumber}."), again);
        Assert.Single(await CounterNotesAsync());
    }

    [Fact]
    public async Task Cancelled_document_is_refused_by_the_confirmation()
    {
        await SeedAsync(InvoiceStatus.Cancelled);

        var e = await Assert.ThrowsAsync<DefaultException>(ExecuteAsync);

        Assert.Equal("Somente documento pendente pode ser confirmado.", e.Message);
        Assert.Empty(await CounterNotesAsync());
    }

    [Theory]
    [InlineData("own")]
    [InlineData("complement")]
    [InlineData("cte")]
    [InlineData("not-rural")]
    public async Task Refuses_non_producer_document(string variant)
    {
        await SeedAsync();
        if (variant == "not-rural")
        {
            var partner = await _s.SapDb.BusinessPartners.SingleAsync(p => p.CardCode == PurchaseNfeTestSeed.Supplier);
            partner.GroupCode = 100;
            await _s.SapDb.SaveChangesAsync();
        }
        else
        {
            await _s.UpdateProducerAsync(p =>
            {
                if (variant == "own") p.IssuerType = DocumentIssuerType.Own;
                if (variant == "complement") p.InvoiceType = PurchaseInvoiceType.ValueComplement;
                if (variant == "cte") p.TaxDocumentKind = TaxDocumentKind.Cte;
            });
        }

        var e = await Assert.ThrowsAsync<DefaultException>(ExecuteAsync);

        Assert.Equal(NotProducerMessage, e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await _s.LoadAsync(_s.ProducerKey)).InvoiceStatus);
        Assert.Empty(await CounterNotesAsync());
    }

    [Fact]
    public async Task Missing_document_is_not_found()
    {
        await SeedAsync();

        var e = await Assert.ThrowsAsync<NotFoundException>(() => Service().ExecuteAsync(Guid.NewGuid(), "ana"));

        Assert.Equal("Documento de entrada não encontrado.", e.Message);
    }

    [Fact]
    public async Task Refuses_with_key_off()
    {
        await SeedAsync(coverage: false);

        var e = await Assert.ThrowsAsync<DefaultException>(ExecuteAsync);

        Assert.Equal("A cobertura fiscal não está ligada.", e.Message);
        Assert.Equal(InvoiceStatus.Pending, (await _s.LoadAsync(_s.ProducerKey)).InvoiceStatus);
        Assert.Empty(await CounterNotesAsync());
    }

    [Fact]
    public async Task Uses_non_reentrant_lock_without_nesting()
    {
        await SeedAsync();

        var result = await ExecuteAsync();

        Assert.NotNull(result.CounterNoteKey);
        Assert.Equal([_s.ProducerKey, _s.ProducerKey], _s.Base.Lock.LockedKeys);
        Assert.Equal((0, 0), (_s.Base.Lock.ReentrantRefusals, _s.Base.Lock.LocksHeld));
    }

    // ---------- controller ----------

    private PurchaseInvoicesConfirmWithCounterNoteController Controller(string erp = "SAPB1", params string[] permissions)
    {
        var configuration = TestConfiguration.Erp(erp);
        var services = new ServiceCollection()
            .AddSingleton(Service())
            .AddSingleton(new FiscalCoverageSummaryService(_s.Db.Context, null!, configuration,
                new FakeUserPermissions(permissions)));
        return new PurchaseInvoicesConfirmWithCounterNoteController(configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")),
                    RequestServices = services.BuildServiceProvider(),
                },
            },
        };
    }

    [Fact]
    public async Task Controller_requires_the_permission_and_sap()
    {
        await SeedAsync();
        var parameters = new ODataActionParameters { ["Key"] = _s.ProducerKey };

        Assert.IsType<NotFoundResult>(await Controller("STANDALONE").PostAsync(parameters));

        var forbidden = Assert.IsType<ObjectResult>(await Controller().PostAsync(parameters));
        Assert.Equal((403, "Você não tem permissão para alterar a cobertura fiscal."), (forbidden.StatusCode, forbidden.Value));
        Assert.Equal(InvoiceStatus.Pending, (await _s.LoadAsync(_s.ProducerKey)).InvoiceStatus);

        var controller = Controller(permissions: "FISCAL_COVERAGE_MANAGE");
        Assert.IsType<BadRequestODataResult>(await controller.PostAsync(null));
        Assert.IsType<NotFoundODataResult>(
            await controller.PostAsync(new ODataActionParameters { ["Key"] = Guid.NewGuid() }));

        var result = Assert.IsType<ProducerEntryResultDto>(
            Assert.IsType<OkObjectResult>(await controller.PostAsync(parameters)).Value);
        Assert.NotNull(result.CounterNoteKey);
        Assert.Equal("ana", (await _s.LoadAsync(_s.ProducerKey)).ApprovedBy);
    }

    [Fact]
    public async Task Controller_maps_a_business_refusal_to_bad_request()
    {
        await SeedAsync(InvoiceStatus.Cancelled);

        var bad = Assert.IsType<BadRequestODataResult>(await Controller(permissions: "FISCAL_COVERAGE_MANAGE")
            .PostAsync(new ODataActionParameters { ["Key"] = _s.ProducerKey }));

        Assert.Equal("Somente documento pendente pode ser confirmado.", bad.Error.Message);
    }

    // ---------- EDM ----------

    [Fact]
    public void Edm_exposes_the_action_with_the_key_and_the_result()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();

        var action = builder.GetEdmModel().SchemaElements.OfType<IEdmAction>()
            .Single(a => a.Name == "PurchaseInvoicesConfirmWithCounterNote");

        Assert.False(action.IsBound);
        var key = Assert.Single(action.Parameters);
        Assert.Equal(("Key", "Edm.Guid"), (key.Name, key.Type.FullName()));
        var properties = ((IEdmStructuredType)action.ReturnType.Definition).StructuralProperties()
            .OrderBy(p => p.Name).Select(p => (p.Name, p.Type.IsNullable));
        Assert.Equal([("CounterNoteKey", true), ("Message", true), ("ProducerInvoiceKey", false)], properties);
    }
}
