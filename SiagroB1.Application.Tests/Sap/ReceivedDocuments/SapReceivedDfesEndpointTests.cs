using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Web.Actions.Nfe;
using SiagroB1.Web.Controllers;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>
/// GAC-1226 A2: o contrato OData da caixa (conjunto <c>SapReceivedDfes</c>, mesmo tipo do <c>ReceivedDfes</c>), a função de
/// estado e a action "Atualizar".
/// </summary>
public class SapReceivedDfesEndpointTests
{
    private static IEdmModel Model()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();
        return builder.GetEdmModel();
    }

    // ---------- EDM ----------

    [Fact]
    public void Edm_exposes_the_inbox_set_over_the_received_dfe_type()
    {
        var model = Model();
        var inbox = model.EntityContainer.FindEntitySet("SapReceivedDfes")!.EntityType;

        Assert.Same(model.EntityContainer.FindEntitySet("ReceivedDfes")!.EntityType, inbox);
        foreach (var name in new[]
                 {
                     "Source", "AddonDocumentId", "Number", "Series", "Cfop", "OperationNature", "CardCode",
                     "OperationConfirmedAt", "SapDocEntry", "SapIsDraft", "SapPostedAt", "SapPostedBy", "CoverageSituation",
                 })
            Assert.True(inbox.FindProperty(name) is not null, name);

        Assert.Null(inbox.FindProperty("Xml"));
        Assert.Null(inbox.FindProperty("ManifestationProcEventXml"));
    }

    [Fact]
    public void Edm_exposes_the_status_function_the_sync_action_and_the_branch_of_the_xml()
    {
        var model = Model();

        var status = model.SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "SapReceivedDfesSyncStatus");
        Assert.Empty(status.Parameters);
        Assert.Equal(["Enabled", "LastError", "LastRunAt", "LastSuccessAt", "UnmappedCompanies"],
            ((IEdmStructuredType)status.ReturnType.Definition).StructuralProperties().Select(p => p.Name).OrderBy(n => n));

        var sync = model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "SapReceivedDfesSyncNow");
        Assert.False(sync.IsBound);
        Assert.Empty(sync.Parameters);
        Assert.Equal(["Error", "Message", "NewDocuments", "Skipped", "UpdatedDocuments"],
            ((IEdmStructuredType)sync.ReturnType.Definition).StructuralProperties().Select(p => p.Name).OrderBy(n => n));

        var xml = model.SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "ReceivedDfesXml");
        Assert.NotNull(((IEdmStructuredType)xml.ReturnType.Definition).FindProperty("BranchCode"));
    }

    [Fact]
    public void Edm_exposes_the_entry_preview_as_an_unbound_function()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "ReceivedDfesEntryPreview");

        Assert.False(function.IsBound);
        Assert.Equal("Id", Assert.Single(function.Parameters).Name);
        Assert.Equal(["Id", "Message", "Mode", "SapDocEntry", "SapDocNum", "Warning"],
            ((IEdmStructuredType)function.ReturnType.Definition).StructuralProperties().Select(p => p.Name).OrderBy(n => n));
    }

    [Fact]
    public void Edm_exposes_the_adoption_as_an_unbound_action_returning_the_document_key()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "ReceivedDfesAdopt");

        Assert.False(action.IsBound);
        var id = Assert.Single(action.Parameters);
        Assert.Equal(("Id", "Edm.Int32"), (id.Name, id.Type.FullName()));
        Assert.Equal("Edm.Guid", action.ReturnType.FullName());
    }

    // ---------- rotas ----------

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var database = Guid.NewGuid().ToString();
        var seed = TestDb.CreateUnitOfWork(database);
        seed.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = true,
            PurchaseCoverageStartDate = new DateTime(2026, 12, 1),
        });
        foreach (var (number, source, situation) in new[]
                 {
                     (1, ReceivedDfeSource.SapAddon, DfeInvoiceSituation.Authorized),
                     (2, ReceivedDfeSource.SapAddon, DfeInvoiceSituation.Cancelled),
                     (3, ReceivedDfeSource.SapAddon, DfeInvoiceSituation.Authorized),
                     (4, ReceivedDfeSource.Sefaz, DfeInvoiceSituation.Authorized),
                 })
            seed.Context.ReceivedDfes.Add(new ReceivedDfe
            {
                BranchCode = "01", AccessKey = number.ToString().PadLeft(44, '0'), Number = number, Source = source,
                Situation = situation, ManifestationStatus = DfeManifestationStatus.Confirmed, Xml = "<nfeProc/>",
                CreatedAt = DateTimeOffset.Now,
            });
        await seed.SaveChangesAsync();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Development",
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped<IUnitOfWork>(_ => TestDb.CreateUnitOfWork(database));
        builder.Services.AddScoped(sp => new SapReceivedDfesQueryService(sp.GetRequiredService<IUnitOfWork>(),
            TestConfiguration.Erp("SAPB1")));
        builder.Services.AddScoped<ReceivedDfesGetService>();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(SapReceivedDfesController).Assembly)
            .AddOData(o =>
            {
                o.EnableQueryFeatures(null);
                o.AddRouteComponents("odata", Model());
            });

        var app = builder.Build();
        app.UseRouting();
        app.MapControllers();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static IEnumerable<int> Numbers(JsonElement json) =>
        json.GetProperty("value").EnumerateArray().Select(x => x.GetProperty("Number").GetInt32());

    [Fact]
    public async Task Inbox_url_supports_count_filter_orderby_and_paging_and_hides_the_xml()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var page = await GetJsonAsync(client, "/odata/SapReceivedDfes?$count=true&$orderby=Number desc&$skip=1&$top=1");
        Assert.EndsWith("$metadata#SapReceivedDfes", page.GetProperty("@odata.context").GetString());
        Assert.Equal(3, page.GetProperty("@odata.count").GetInt32());
        Assert.Equal([2], Numbers(page));
        Assert.False(page.GetProperty("value")[0].TryGetProperty("Xml", out var _));

        var cancelled = await GetJsonAsync(client, "/odata/SapReceivedDfes?$filter=Situation eq 'Cancelled'");
        Assert.Equal([2], Numbers(cancelled));
    }

    [Fact]
    public async Task Today_set_keeps_listing_everything()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var json = await GetJsonAsync(client, "/odata/ReceivedDfes?$orderby=Number");

        Assert.EndsWith("$metadata#ReceivedDfes", json.GetProperty("@odata.context").GetString());
        Assert.Equal([1, 2, 3, 4], Numbers(json));
    }

    // ---------- "Atualizar" ----------

    private sealed class RecordingSync() : SapReceivedDocumentSyncService(null!, null!, null!, null!, null!, null!)
    {
        public int Runs { get; private set; }

        public override Task<SapReceivedSyncResult> ExecuteNowAsync(CancellationToken ct = default)
        {
            Runs++;
            return Task.FromResult(new SapReceivedSyncResult(2, 1, 0, null));
        }
    }

    private static async Task<(ReceivedDfesActionsController Controller, RecordingSync Sync)> ControllerAsync(
        string erp, bool purchase = true)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = purchase,
            PurchaseCoverageStartDate = new DateTime(2026, 12, 1),
        });
        await db.SaveChangesAsync();

        var sync = new RecordingSync();
        var configuration = TestConfiguration.Erp(erp);
        var controller = new ReceivedDfesActionsController(null!, null!, null!,
            new SapReceivedDfesQueryService(db, configuration), configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<SapReceivedDocumentSyncService>(sync).BuildServiceProvider(),
                },
            },
        };
        return (controller, sync);
    }

    [Fact]
    public async Task SyncNow_runs_the_copy_and_returns_the_result()
    {
        var (controller, sync) = await ControllerAsync("SAPB1");

        var result = await controller.SapReceivedSyncNowAsync(default);

        Assert.Equal(new SapReceivedSyncResult(2, 1, 0, null), Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(1, sync.Runs);
    }

    [Fact]
    public async Task SyncNow_is_not_found_outside_sap()
    {
        var (controller, sync) = await ControllerAsync("STANDALONE");

        Assert.IsType<NotFoundResult>(await controller.SapReceivedSyncNowAsync(default));
        Assert.Equal(0, sync.Runs);
    }

    [Fact]
    public async Task SyncNow_refuses_with_the_key_off()
    {
        var (controller, sync) = await ControllerAsync("SAPB1", purchase: false);

        var bad = Assert.IsType<BadRequestODataResult>(await controller.SapReceivedSyncNowAsync(default));

        Assert.Equal("A cobertura fiscal não está ligada.", bad.Error.Message);
        Assert.Equal(0, sync.Runs);
    }
}
