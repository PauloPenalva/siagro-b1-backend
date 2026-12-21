using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.SalesInvoices;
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
    private const string UnavailableText = "O TaxPlus não está disponível agora.";

    private const string BranchCnpj = "11735975000265";

    /// <summary>
    /// Chave de NF-e de 44 dígitos (cUF, AAMM, CNPJ do emitente, modelo, série, número, tpEmis, cNF, DV) da nota 123 série 1
    /// da filial do cenário; <paramref name="n"/> vai no cNF, para chaves diferentes da mesma nota.
    /// </summary>
    internal static string Key(int n, string cnpj = BranchCnpj, string model = "55", int series = 1, int number = 123) =>
        "35" + "2612" + cnpj + model + series.ToString("D3") + number.ToString("D9") + "1" + n.ToString("D8") + "0";

    private static FakeTaxPlusApiClient Api() => new("1", "11735975000265", "B1", 1, Key(0), "1", FiscalCoverageSeed.Customer);

    /// <summary>O documento de cada chave: autorizado e com a mesma chave pedida.</summary>
    private static FakeTaxPlusApiClient AuthorizedApi()
    {
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key };
        return api;
    }

    private static FiscalKeyVerificationService Service(FiscalCoverageSeed seed, ITaxPlusApiClient? api, int minute = 0,
        string erp = "SAPB1", FakeNfeNumberReservationService? reservation = null, TimeProvider? clock = null) =>
        new(seed.NewDb().Context, TestConfiguration.Erp(erp),
            clock ?? new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 10, minute, 0, TimeSpan.Zero)),
            NullLogger<FiscalKeyVerificationService>.Instance,
            reservation ?? new FakeNfeNumberReservationService { NonReentrant = true }, api);

    /// <summary>NF de venda normal confirmada, com a nota informada à mão (chave de 44 dígitos): vínculo Pending. A filial
    /// "01" do cenário é cadastrada (com o CNPJ da chave) na primeira nota.</summary>
    private static async Task<SalesInvoice> HandNoteAsync(FiscalCoverageSeed seed, string? key, int minutesOld = 0,
        int? draftEntry = null, string number = "123")
    {
        await EnsureBranchAsync(seed);
        return await seed.InvoiceAsync(1_000m, seed.Contract45, configure: (invoice, _) =>
        {
            invoice.ChaveNFe = key;
            invoice.TaxDocumentNumber = number;
            invoice.TaxDocumentSeries = "1";
            invoice.SapDraftEntry = draftEntry;
            invoice.InvoiceDate = FiscalCoverageSeed.InvoiceDate.AddMinutes(-minutesOld);
        });
    }

    /// <summary>Filial "01" do cenário com o CNPJ formatado, como vem do cadastro (uma vez por cenário).</summary>
    internal static async Task EnsureBranchAsync(FiscalCoverageSeed seed, string? taxId = "11.735.975/0002-65")
    {
        var db = seed.NewDb();
        if (await db.Context.Branchs.AnyAsync(b => b.Code == "01"))
            return;
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "FILIAL PILAR", TaxId = taxId });
        await db.SaveChangesAsync();
    }

    private static async Task SetBranchTaxIdAsync(FiscalCoverageSeed seed, string? taxId)
    {
        var db = seed.NewDb();
        (await db.Context.Branchs.SingleAsync(b => b.Code == "01")).TaxId = taxId;
        await db.SaveChangesAsync();
    }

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

    // --- Conferência real de 21/12/2026 (correção 2): a chave precisa ser DESTA nota, não só autorizada. ---

    private static async Task AssertStillPendingAsync(FiscalCoverageSeed seed, Guid noteKey)
    {
        Assert.Null((await ReadAsync(seed, noteKey)).FiscalKeyVerifiedAt);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Fact]
    public async Task Key_of_another_issuer_is_refused_without_calling_the_api()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1, cnpj: "33333333000191"));
        var api = AuthorizedApi();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));

        Assert.Equal("A chave informada é de outra nota: emitente CNPJ 33.333.333/0001-91, e a filial do documento é " +
                     "CNPJ 11.735.975/0002-65.", e.Message);
        Assert.Empty(api.KeyQueries);
        await AssertStillPendingAsync(seed, note.Key);
    }

    [Fact]
    public async Task Key_of_another_number_or_series_is_refused_without_calling_the_api()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1, series: 2, number: 198236));
        var api = AuthorizedApi();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));

        Assert.Equal("A chave informada é de outra nota: número 198236 série 2, e o documento é a NF 123 série 1.", e.Message);
        Assert.Empty(api.KeyQueries);
        await AssertStillPendingAsync(seed, note.Key);
    }

    [Fact]
    public async Task Key_of_another_model_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1, model: "57"));

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None));

        Assert.Equal("A chave informada não é de NF-e: modelo 57.", e.Message);
        await AssertStillPendingAsync(seed, note.Key);
    }

    [Fact]
    public async Task Note_of_another_value_in_TaxPlus_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1)); // 1.000 kg × R$ 2,00
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key, DocumentTotal = 80_725.40m };

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));

        Assert.Equal("A chave informada é de outra nota: valor R$ 80.725,40, e o documento vale R$ 2.000,00.", e.Message);
        await AssertStillPendingAsync(seed, note.Key);
    }

    [Fact]
    public async Task Note_of_another_issuer_in_TaxPlus_is_refused()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key, IssuerTaxId = "33333333000191" };

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));

        Assert.Equal("A chave informada é de outra nota: emitente CNPJ 33.333.333/0001-91, e a filial do documento é " +
                     "CNPJ 11.735.975/0002-65.", e.Message);
        await AssertStillPendingAsync(seed, note.Key);
    }

    [Theory]
    [InlineData(2_000.00)]
    [InlineData(2_000.01)]
    [InlineData(1_999.99)]
    public async Task Note_of_the_same_issuer_number_and_value_is_verified(double total)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with
        {
            AccessKey = key, DocumentTotal = (decimal)total, IssuerTaxId = BranchCnpj,
        };

        Assert.Equal(FiscalKeyVerification.Verified, await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);
    }

    // --- Rodada 2 da revisão ---

    /// <summary>M4: o SAP grava o preço com 6 casas; 80.000 kg × 1,98333333 vale 158.666,67 no Siagro e 158.666,64 no SAP.
    /// A tolerância é a do casamento de linha da correção 1 (0,01 + 0,000001 × kg do documento).</summary>
    [Theory]
    [InlineData(158_666.64, true)]
    [InlineData(158_665.67, false)]
    public async Task Value_tolerance_grows_with_the_quantity_like_the_sap_line_match(double noteTotal, bool verified)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        await EnsureBranchAsync(seed);
        var note = await seed.InvoiceAsync(80_000m, seed.Contract45, configure: (invoice, item) =>
        {
            invoice.ChaveNFe = Key(1);
            invoice.TaxDocumentNumber = "123";
            invoice.TaxDocumentSeries = "1";
            item.UnitPrice = 1.98333333m;
        });
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key, DocumentTotal = (decimal)noteTotal };

        if (verified)
            Assert.Equal(FiscalKeyVerification.Verified, await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));
        else
            Assert.Equal("A chave informada é de outra nota: valor R$ 158.665,67, e o documento vale R$ 158.666,67.",
                (await Assert.ThrowsAsync<DefaultException>(() => Service(seed, api).VerifyAsync(note.Key, CancellationToken.None))).Message);
    }

    /// <summary>M8: número digitado com zeros à esquerda é o mesmo número da chave.</summary>
    [Fact]
    public async Task Number_typed_with_leading_zeros_matches_the_key()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1), number: "000123");

        Assert.Equal(FiscalKeyVerification.Verified, await Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None));
    }

    /// <summary>M8: filial sem CNPJ no cadastro: não dá para saber se a chave é desta filial. Recusa clara, sem chamar o TaxPlus.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Branch_without_tax_id_refuses_with_a_clear_message(string? taxId)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        await SetBranchTaxIdAsync(seed, taxId);
        var api = AuthorizedApi();

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, api).VerifyAsync(note.Key, CancellationToken.None));

        Assert.Equal("A filial 01 do documento não tem CNPJ/CPF cadastrado: não é possível conferir o emitente da chave.", e.Message);
        Assert.Empty(api.KeyQueries);
        await AssertStillPendingAsync(seed, note.Key);
    }

    /// <summary>M8: filial com CPF (produtor): a chave guarda o CPF com três zeros à esquerda no lugar do CNPJ.</summary>
    [Fact]
    public async Task Issuer_with_a_cpf_in_the_key_matches_a_branch_with_that_cpf_and_refuses_another()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var mine = await HandNoteAsync(seed, Key(1, cnpj: "00012345678909"));
        var other = await HandNoteAsync(seed, Key(2, cnpj: "00098765432100"), minutesOld: 1);
        await SetBranchTaxIdAsync(seed, "123.456.789-09");

        Assert.Equal(FiscalKeyVerification.Verified, await Service(seed, AuthorizedApi()).VerifyAsync(mine.Key, CancellationToken.None));
        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(seed, AuthorizedApi()).VerifyAsync(other.Key, CancellationToken.None));
        Assert.Equal("A chave informada é de outra nota: emitente CPF 987.654.321-00, e a filial do documento é CPF 123.456.789-09.",
            e.Message);
    }

    [Fact]
    public async Task Round_keeps_a_mismatching_note_pending_and_does_not_ask_TaxPlus_for_a_key_of_another_note()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var otherIssuer = await HandNoteAsync(seed, Key(1, cnpj: "33333333000191"));
        var otherValue = await HandNoteAsync(seed, Key(2), minutesOld: 1);
        var api = Api();
        api.ByKey = key => api.Document(TaxPlusStatus.Authorized) with { AccessKey = key, DocumentTotal = 80_725.40m };

        await Service(seed, api).VerifyPendingAsync(CancellationToken.None);

        Assert.Equal([Key(2)], api.KeyQueries);
        Assert.Null((await ReadAsync(seed, otherIssuer.Key)).FiscalKeyVerifiedAt);
        Assert.Null((await ReadAsync(seed, otherValue.Key)).FiscalKeyVerifiedAt);
        Assert.All(await seed.LinksAsync(), l => Assert.Equal(FiscalCoverageStatus.Pending, l.Status));
    }

    [Fact]
    public async Task Api_down_does_not_break_the_sync_round_and_the_action_answers_in_portuguese()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var other = await HandNoteAsync(seed, Key(2), minutesOld: 5);
        var api = AuthorizedApi();
        api.FailKeyQueryWith = new TaxPlusApiException(UnavailableText, transient: true);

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
    public async Task Round_asks_for_at_most_20_newest_first()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        // 30 notas sem resposta: a chave i é a i-ésima mais nova (0 = a mais nova).
        for (var i = 0; i < 30; i++) await HandNoteAsync(seed, Key(100 + i), minutesOld: i);

        var api = Api();
        await Service(seed, api).VerifyPendingAsync(CancellationToken.None);

        Assert.Equal(20, api.KeyQueries.Count);
        Assert.Equal(20, api.KeyQueries.Distinct().Count());
        Assert.Equal(Enumerable.Range(100, 10).Select(n => Key(n)), api.KeyQueries.Take(10));
    }

    /// <summary>
    /// Nota "não encontrada" não fica de fora para sempre: com rodadas a um intervalo de distância (15 min, 1 h, 1 dia),
    /// as 35 notas são todas consultadas em ceil(25/10) = 3 rodadas (uma a mais, pela volta ao começo).
    /// </summary>
    [Theory]
    [InlineData(15)]
    [InlineData(60)]
    [InlineData(1440)]
    public async Task Rounds_one_interval_apart_cover_every_candidate(int intervalMinutes)
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        {
            var db = seed.NewDb();
            (await db.Context.SapIntegrationSettings.SingleAsync()).InvoiceSyncIntervalMinutes = intervalMinutes;
            await db.SaveChangesAsync();
        }
        for (var i = 0; i < 35; i++) await HandNoteAsync(seed, Key(100 + i), minutesOld: i);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 10, 7, 0, TimeSpan.Zero));
        var asked = new HashSet<string>();

        for (var round = 0; round < 4; round++)
        {
            var api = Api();
            await Service(seed, api, clock: clock).VerifyPendingAsync(CancellationToken.None);
            Assert.Equal(20, api.KeyQueries.Count);
            asked.UnionWith(api.KeyQueries);
            clock.Advance(TimeSpan.FromMinutes(intervalMinutes));
        }

        Assert.Equal(35, asked.Count);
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

    // ---------------------------------------------------------------- trava e documento que mudou durante a chamada

    [Fact]
    public async Task A_busy_document_lock_answers_busy_in_the_action_and_skips_in_the_round()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var busy = new FakeNfeNumberReservationService { EmissionBusy = true };

        var error = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, AuthorizedApi(), reservation: busy).VerifyAsync(note.Key, CancellationToken.None));
        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, error.Message);

        await Service(seed, AuthorizedApi(), reservation: busy).VerifyPendingAsync(CancellationToken.None);

        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
    }

    [Fact]
    public async Task The_lock_is_taken_after_the_api_call_and_released()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var reservation = new FakeNfeNumberReservationService { NonReentrant = true };
        var api = AuthorizedApi();
        var locksDuringCall = -1;
        var inner = api.ByKey!;
        api.ByKey = key => { locksDuringCall = reservation.LocksHeld; return inner(key); };

        await Service(seed, api, reservation: reservation).VerifyAsync(note.Key, CancellationToken.None);

        Assert.Equal(0, locksDuringCall);
        Assert.Equal(1, reservation.LockAttempts);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Document_deleted_during_the_call_answers_NotFound()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var api = AuthorizedApi();
        var inner = api.ByKey!;
        api.ByKey = key =>
        {
            var db = seed.NewDb();
            db.Context.SalesInvoices.Remove(db.Context.SalesInvoices.Single(i => i.Key == note.Key));
            db.Context.SaveChanges();
            return inner(key);
        };

        var result = await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None);

        Assert.Equal(FiscalKeyVerification.NotFound, result);
    }

    [Fact]
    public async Task Document_no_longer_live_during_the_call_is_not_written()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var api = AuthorizedApi();
        var inner = api.ByKey!;
        api.ByKey = key =>
        {
            var db = seed.NewDb();
            db.Context.SalesInvoices.Single(i => i.Key == note.Key).InvoiceStatus = InvoiceStatus.Cancelled;
            db.Context.SaveChanges();
            return inner(key);
        };

        var result = await Service(seed, api).VerifyAsync(note.Key, CancellationToken.None);

        Assert.Equal(FiscalKeyVerification.NotFound, result);
        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
        Assert.All(await seed.LinksAsync(), l => Assert.NotEqual(FiscalCoverageStatus.Active, l.Status));
    }

    // ---------------------------------------------------------------- PUT/PATCH/POST genéricos

    private static SalesInvoicesUpdateService Update(UnitOfWork db) =>
        new(db, new FakeBusinessPartnerService(names: new() { [FiscalCoverageSeed.Customer] = "CLIENTE" }),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db),
            NullLogger<SalesInvoicesUpdateService>.Instance);

    [Fact]
    public async Task Patch_changing_the_key_of_a_verified_note_clears_the_verification_and_reopens_the_link()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        await Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None);
        var active = Assert.Single(await seed.LinksAsync());

        // O PATCH entrega a entidade já rastreada e mutada: o "antes" vem do OriginalValues.
        var db = seed.NewDb();
        var tracked = await db.Context.SalesInvoices.SingleAsync(i => i.Key == note.Key);
        tracked.ChaveNFe = Key(2);
        await Update(db).ExecuteAsync(note.Key, tracked, User);

        Assert.Null((await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt);
        var links = await seed.LinksAsync();
        Assert.Equal((FiscalCoverageStatus.Reversed, "Chave da NF alterada"),
            (links.Single(l => l.Key == active.Key).Status, links.Single(l => l.Key == active.Key).ReversalReason));
        Assert.Equal(FiscalCoverageStatus.Pending, links.Single(l => l.Key != active.Key).Status);
    }

    [Fact]
    public async Task Patch_cannot_write_the_server_owned_coverage_fields()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        var db = seed.NewDb();
        var tracked = await db.Context.SalesInvoices.SingleAsync(i => i.Key == note.Key);
        tracked.FiscalKeyVerifiedAt = DateTime.Now;
        tracked.SapNoteCancelledAt = DateTime.Now;
        tracked.IsAdvanceBilling = true;

        await Update(db).ExecuteAsync(note.Key, tracked, User);

        var saved = await ReadAsync(seed, note.Key);
        Assert.Null(saved.FiscalKeyVerifiedAt);
        Assert.Null(saved.SapNoteCancelledAt);
        Assert.False(saved.IsAdvanceBilling);
        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Fact]
    public async Task Put_with_a_separate_body_cannot_write_the_server_owned_coverage_fields()
    {
        var seed = await FiscalCoverageSeed.CreateAsync();
        var note = await HandNoteAsync(seed, Key(1));
        await Service(seed, AuthorizedApi()).VerifyAsync(note.Key, CancellationToken.None);
        var verifiedAt = (await ReadAsync(seed, note.Key)).FiscalKeyVerifiedAt;
        var body = new SalesInvoice
        {
            Key = note.Key, CardCode = FiscalCoverageSeed.Customer, BranchCode = "01", InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceType = SalesInvoiceType.Normal, InvoiceDate = note.InvoiceDate, TaxDocumentKind = TaxDocumentKind.Nfe,
            ChaveNFe = Key(1), TaxDocumentNumber = "123", TaxDocumentSeries = "1",
            FiscalKeyVerifiedAt = null, SapNoteCancelledAt = DateTime.Now, IsAdvanceBilling = true,
        };

        await Update(seed.NewDb()).ExecuteAsync(note.Key, body, User);

        var saved = await ReadAsync(seed, note.Key);
        Assert.Equal(verifiedAt, saved.FiscalKeyVerifiedAt);
        Assert.Null(saved.SapNoteCancelledAt);
        Assert.False(saved.IsAdvanceBilling);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.LinksAsync()).Status);
    }

    [Fact]
    public void Create_resets_the_server_owned_coverage_fields_of_the_body()
    {
        var body = new SalesInvoice
        {
            CardCode = "C", FiscalKeyVerifiedAt = DateTime.Now, SapNoteCancelledAt = DateTime.Now, IsAdvanceBilling = true,
        };

        SalesInvoiceNfeLock.ResetIssuanceFields(body);

        Assert.Null(body.FiscalKeyVerifiedAt);
        Assert.Null(body.SapNoteCancelledAt);
        Assert.False(body.IsAdvanceBilling);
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
