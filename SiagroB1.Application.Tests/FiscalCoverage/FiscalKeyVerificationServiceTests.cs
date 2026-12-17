using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Application.Interfaces;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Web.Actions.FiscalCoverage;
using System.Security.Claims;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// GAC-1226 §5.3, "Nota informada à mão": o vínculo fica Pending até o TaxPlus confirmar a chave como autorizada. Nada
/// aqui fala com o TaxPlus real: o cliente é o <see cref="FakeTaxPlusApiClient"/>.
/// </summary>
public class FiscalKeyVerificationServiceTests
{
    private const string User = "maria";

    private static string Key(int n) => n.ToString("D44");

    private static FakeTaxPlusApiClient Api() => new("1", "11735975000265", "B1", 1, Key(0), "1", FiscalCoverageSeed.Customer);

    /// <summary>O documento de cada chave: autorizado e com a mesma chave pedida.</summary>
    private static FakeTaxPlusApiClient AuthorizedApi()
    {
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key };
        return api;
    }

    private static FiscalKeyVerificationService Service(FiscalCoverageSeed seed, ITaxPlusApiClient? api, int minute = 0,
        string erp = "SAPB1") =>
        new(seed.NewDb().Context, TestConfiguration.Erp(erp),
            new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 10, minute, 0, TimeSpan.Zero)),
            NullLogger<FiscalKeyVerificationService>.Instance, api);

    /// <summary>NF de venda normal confirmada, com a nota informada à mão (chave de 44 dígitos): vínculo Pending.</summary>
    private static Task<SalesInvoice> HandNoteAsync(FiscalCoverageSeed seed, string? key, int minutesOld = 0, int? draftEntry = null) =>
        seed.InvoiceAsync(1_000m, seed.Contract45, configure: (invoice, _) =>
        {
            invoice.ChaveNFe = key;
            invoice.TaxDocumentNumber = "123";
            invoice.TaxDocumentSeries = "1";
            invoice.SapDraftEntry = draftEntry;
            invoice.InvoiceDate = FiscalCoverageSeed.InvoiceDate.AddMinutes(-minutesOld);
        });

    private static async Task<SalesInvoice> ReadAsync(FiscalCoverageSeed seed, Guid key) =>
        await seed.NewDb().Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key);

    [Fact]
    public async Task Authorized_key_activates_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);
        var api = AuthorizedApi();

        var result = await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None);

        Assert.Equal(FiscalKeyVerification.Verified, result);
        Assert.Equal(Key(1), Assert.Single(api.KeyQueries));
        Assert.NotNull((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(8)]
    public async Task Key_of_another_status_or_not_found_keeps_it_pending(int? statusId)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var api = Api();
        api.ByKey = key => statusId is { } s ? api.Document(s) with { AccessKey = key } : null;

        var result = await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None);

        Assert.Equal(statusId is null ? FiscalKeyVerification.NotFound : FiscalKeyVerification.NotAuthorized, result);
        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Fact]
    public async Task Answer_with_a_different_key_is_ignored()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var api = Api();
        api.ByKey = _ => api.Document(TaxPlusStatus.Authorized) with { AccessKey = Key(2) };

        var result = await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None);

        Assert.Equal(FiscalKeyVerification.NotFound, result);
        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123")]
    public async Task Document_without_a_valid_key_answers_NoKey_without_calling_the_api(string? key)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, key);
        var api = AuthorizedApi();

        Assert.Equal(FiscalKeyVerification.NoKey, await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));
        Assert.Empty(api.KeyQueries);
    }

    [Fact]
    public async Task Api_down_does_not_break_the_sync_round_and_the_action_answers_in_portuguese()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var other = await HandNoteAsync(seed, Key(2), minutesOld: 5);
        var api = AuthorizedApi();
        api.FailKeyQueryWith = new TaxPlusApiException(TaxPlusApiOptions_Unavailable, transient: true);

        // Rodada: log e próxima rodada; para na primeira falha transitória (a API está fora para todos).
        await Service(seed, api).VerifyPendingAsync(CancellationToken.None);
        Assert.Single(api.KeyQueries);
        Assert.All(await seed.LinksAsync(), l => Assert.Equal(FiscalCoverageStatus.Pending, l.Status));

        // Ação: recusa de negócio clara, nunca a exceção da API.
        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));
        Assert.Contains("TaxPlus", error.Message);

        // Falha definitiva (não transitória) de uma nota não impede as outras.
        var second = AuthorizedApi();
        second.ByKey = key => key == Key(1)
            ? throw new TaxPlusApiException("O TaxPlus recusou a requisição (HTTP 400).", transient: false)
            : second.Document(TaxPlusStatus.Authorized) with { AccessKey = key };
        await Service(seed, second).VerifyPendingAsync(CancellationToken.None);
        Assert.NotNull((await ReadAsync(seed, other.Key)).FiscalKeyVerifiedAt);
        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
    }

    private const string TaxPlusApiOptions_Unavailable = "O TaxPlus não está disponível agora.";

    [Fact]
    public async Task Without_the_TaxPlus_addon_the_action_refuses()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var service = Service(seed, api: null);

        var error = await Assert.ThrowsAsync<DefaultException>(() => service.VerifyAsync(note.Key, CancellationToken.None));
        Assert.Equal("A conferência da chave exige o add-on TaxPlus.", error.Message);

        await service.VerifyPendingAsync(CancellationToken.None);
        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
    }

    [Fact]
    public async Task Coverage_off_or_standalone_does_nothing()
    {
        var off = await FiscalCoverageSeed.CreateAsync();
        var offNote = await HandNoteAsync(off, Key(1));
        {
            var db = off.NewDb();
            (await db.Context.SapIntegrationSettings.SingleAsync()).FiscalCoverageEnabled = false;
            await db.SaveChangesAsync();
        }
        var api = AuthorizedApi();

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(off, api).VerifyAsync(offNote.Key, CancellationToken.None));
        Assert.Equal("A cobertura fiscal não está ligada.", error.Message);
        await Service(off, api).VerifyPendingAsync(CancellationToken.None);

        var standalone = await FiscalCoverageSeed.CreateAsync();
        var standaloneNote = await HandNoteAsync(standalone, Key(1));
        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(standalone, api, erp: "STANDALONE").VerifyAsync(standaloneNote.Key, CancellationToken.None));
        await Service(standalone, api, erp: "STANDALONE").VerifyPendingAsync(CancellationToken.None);

        Assert.Empty(api.KeyQueries);
        Assert.Null((await ReadAsync(off, offNote.Key)).FiscalKeyVerifiedAt);
        Assert.Null((await ReadAsync(standalone, standaloneNote.Key)).FiscalKeyVerifiedAt);
    }

    [Fact]
    public async Task Round_checks_only_pending_hand_notes_with_a_key_and_no_draft()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var candidate = await HandNoteAsync(seed, Key(1));
        await HandNoteAsync(seed, null, minutesOld: 1);
        await HandNoteAsync(seed, "123", minutesOld: 2);
        await HandNoteAsync(seed, Key(4), minutesOld: 3, draftEntry: 77); // emitida pelo Siagro: a situação vem do add-on
        await seed.InvoiceAsync(1_000m, seed.Contract45, NfeStatus.Authorized, (i, _) => i.ChaveNFe = Key(5)); // vínculo Active
        var api = AuthorizedApi();

        await Service(seed, api).VerifyPendingAsync(CancellationToken.None);

        Assert.Equal([Key(1)], api.KeyQueries);
        Assert.NotNull((await ReadAsync(seed, candidate.Key)).FiscalKeyVerifiedAt);
    }

    [Fact]
    public async Task Round_asks_for_at_most_20_newest_first_and_rotates_the_rest()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // 30 notas sem resposta: a chave i é a i-ésima mais nova (0 = a mais nova).
        for (var i = 0; i < 30; i++) await HandNoteAsync(seed, Key(100 + i), minutesOld: i);

        var first = Api();
        await Service(seed, first, minute: 0).VerifyPendingAsync(CancellationToken.None);
        var second = Api();
        await Service(seed, second, minute: 1).VerifyPendingAsync(CancellationToken.None);

        Assert.Equal(20, first.KeyQueries.Count);
        Assert.Equal(20, second.KeyQueries.Count);
        Assert.Equal(Enumerable.Range(100, 10).Select(Key), first.KeyQueries.Take(10));
        Assert.Equal(Enumerable.Range(100, 10).Select(Key), second.KeyQueries.Take(10));
        // Nenhuma nota "não encontrada" fica de fora para sempre: o resto gira de um minuto para o outro.
        Assert.NotEqual(first.KeyQueries.Skip(10), second.KeyQueries.Skip(10));
        Assert.Equal(20, first.KeyQueries.Distinct().Count());
    }

    [Fact]
    public async Task Changing_the_informed_key_clears_the_verification()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        await Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None);

        // Salvar a mesma chave não limpa a conferência.
        await SetNumberAsync(seed, note.Key, Key(1));
        Assert.NotNull((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);

        await SetNumberAsync(seed, note.Key, Key(2));

        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
    }

    [Fact]
    public async Task Changing_the_key_of_an_active_verified_note_makes_the_link_pending_again()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        await Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None);
        var active = Assert.Single(await seed.LinksAsync());

        await SetNumberAsync(seed, note.Key, Key(2));

        var links = await seed.LinksAsync();
        Assert.Equal(2, links.Count);
        var old = Assert.Single(links, l => l.Key == active.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, "Chave da NF alterada", false), (old.Status, old.ReversalReason, old.ReversedManually));
        Assert.Equal(User, old.ReversedBy);
        var created = Assert.Single(links, l => l.Key != active.Key);
        Assert.Equal(FiscalCoverageStatus.Pending, created.Status);
        Assert.Equal(active.Key, created.ReplacesLinkKey);
        Assert.Equal((active.Quantity, active.Amount, active.SalesContractKey, active.DeliveryItemKey, active.Origin),
            (created.Quantity, created.Amount, created.SalesContractKey, created.DeliveryItemKey, created.Origin));

        // Conferida a nova chave, volta a valer.
        await Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None);
        Assert.Equal(1, (await seed.LinksAsync()).Count(l => l.Status == FiscalCoverageStatus.Active));
    }

    private static Task SetNumberAsync(FiscalCoverageSeed seed, Guid invoiceKey, string key)
    {
        var db = seed.NewDb();
        return new Services.SalesInvoices.SalesInvoicesSetDocumentNumberService(db,
                new Services.SalesInvoices.SalesInvoicesChangeLogService(db.Context))
            .ExecuteAsync(invoiceKey, "123", "1", key, User);
    }

    // ---------------------------------------------------------------- ação

    private static FiscalCoverageVerifyKeyController Controller(FiscalCoverageSeed seed, ITaxPlusApiClient? api, bool allowed)
    {
        var db = seed.NewDb();
        var summary = new FiscalCoverageSummaryService(db.Context,
            new Services.SalesContracts.SalesContractsFixedVolumeService(db.Context), TestConfiguration.Erp("SAPB1"),
            allowed ? new FakeUserPermissions(PermissionCodes.FiscalCoverageManage) : new FakeUserPermissions());
        return new FiscalCoverageVerifyKeyController(Service(seed, api), summary)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, User)], "test")),
                },
            },
        };
    }

    [Fact]
    public async Task The_action_requires_the_manage_permission_and_returns_the_verification_name()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var parameters = new ODataActionParameters { ["Key"] = note.Key };
        var api = AuthorizedApi();

        var denied = Assert.IsType<ObjectResult>(await Controller(seed, api, allowed: false).PostAsync(parameters, default));
        Assert.Equal(403, denied.StatusCode);
        Assert.Equal("Você não tem permissão para alterar a cobertura fiscal.", denied.Value);
        Assert.Empty(api.KeyQueries);

        var ok = Assert.IsType<OkObjectResult>(await Controller(seed, api, allowed: true).PostAsync(parameters, default));
        Assert.Equal("Verified", ok.Value);

        var noParameters = await Controller(seed, api, allowed: true).PostAsync(null, default);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(noParameters).StatusCode);

        var other = await HandNoteAsync(seed, Key(2), minutesOld: 5);
        var failing = Api();
        failing.FailKeyQueryWith = new TaxPlusApiException("fora", transient: true);
        var fail = await Controller(seed, failing, allowed: true).PostAsync(new ODataActionParameters { ["Key"] = other.Key }, default);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(fail).StatusCode);
    }
}
