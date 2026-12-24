using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// "Informar Nota Fiscal" na devolução de venda (GAC-1226, spec 2026-11-30 §6.4): a devolução confirmada sem nota
/// recebe a nota que o CLIENTE emitiu (número, série, chave de 44 dígitos e data), ou a perde na remoção.
/// </summary>
public class SalesReturnInformTaxDocumentServiceTests
{
    // Chave real: DV ok, modelo 55, série 1, número 198238, CNPJ emitente 11735975000265.
    private const string Key = "35261111735975000265550010001982381138560012";
    private const string CustomerCnpj = "11735975000265";
    private const string CardCode = "C0001";
    private static readonly DateTime SaleDate = new(2026, 11, 1);
    private static readonly DateTime Issue = new(2026, 11, 10);

    private sealed class FakeErpTaxDocument(bool allowsRemoval = true) : ISalesReturnErpTaxDocument
    {
        public List<InformTaxDocumentRequest> Registered { get; } = [];
        public Exception? Failure { get; set; }
        public bool AllowsRemoval { get; } = allowsRemoval;

        public Task RegisterAsync(SalesInvoice returnInvoice, InformTaxDocumentRequest request, string userName)
        {
            if (Failure is not null) throw Failure;
            Registered.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTime today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(today.Date.AddHours(15), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class Scenario
    {
        public UnitOfWork Db { get; } = TestDb.CreateUnitOfWork();
        public FakeErpTaxDocument Erp { get; init; } = new();
        public Guid ReturnKey { get; private set; }

        public SalesReturnInformTaxDocumentService Service(string? customerTaxId = CustomerCnpj, bool knownCustomer = true) =>
            new(Db, Erp,
                new FakeBusinessPartnerService(
                    names: knownCustomer ? new() { [CardCode] = "Cliente" } : new(),
                    taxIds: customerTaxId is null ? new() : new() { [CardCode] = customerTaxId }),
                new FixedClock(new DateTime(2026, 11, 20)));

        public async Task SeedAsync(Action<SalesInvoice>? adjust = null)
        {
            var sale = new SalesInvoice
            {
                Key = Guid.NewGuid(), CardCode = CardCode, BranchCode = "01", InvoiceNumber = "V1",
                InvoiceStatus = InvoiceStatus.Confirmed, InvoiceDate = SaleDate,
            };
            var ret = new SalesInvoice
            {
                Key = Guid.NewGuid(), CardCode = CardCode, BranchCode = "01", InvoiceNumber = "D1",
                InvoiceType = SalesInvoiceType.Return, InvoiceStatus = InvoiceStatus.Confirmed, IsNfeReturn = true,
                SalesInvoiceOriginKey = sale.Key, InvoiceDate = new DateTime(2026, 11, 5),
            };
            adjust?.Invoke(ret);
            ReturnKey = ret.Key;
            Db.Context.SalesInvoices.AddRange(sale, ret);
            await Db.SaveChangesAsync();
        }

        public async Task<SalesInvoice> ReloadAsync()
        {
            Db.Context.ChangeTracker.Clear();
            return await Db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == ReturnKey);
        }

        public InformTaxDocumentRequest Request(string number = "198238", string series = "1", string key = Key,
            DateTime? issueDate = null) => new(ReturnKey, number, series, key, issueDate ?? Issue);
    }

    private static async Task AssertRefusedAsync(Scenario s, InformTaxDocumentRequest request, string message,
        SalesReturnInformTaxDocumentService? service = null)
    {
        var ex = await Assert.ThrowsAsync<DefaultException>(() => (service ?? s.Service()).InformAsync(request, "tester"));
        Assert.Equal(message, ex.Message);
        var saved = await s.ReloadAsync();
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Null(saved.ChaveNFe);
        Assert.Null(saved.TaxDocumentNumber);
        Assert.Empty(s.Erp.Registered);
    }

    /// <summary>
    /// GAC-1226 I3: a devolução fiscal (só fiscal) sai pela nota do SAP; a nota emitida pelo cliente é da parte B. Sem esta
    /// recusa o "Informar" apagaria o esboço baseado e lançaria uma nota de crédito externa por cima.
    /// </summary>
    [Fact]
    public async Task Fiscal_return_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.InvoiceType = SalesInvoiceType.FiscalReturn);

        await AssertRefusedAsync(s, s.Request(),
            "A devolução fiscal própria sai pela nota do SAP; a devolução emitida pelo cliente se registra em Ajustes fiscais de venda → Registrar devolução do cliente.");
    }

    [Fact]
    public async Task Informing_stores_the_five_fields_and_the_state_becomes_informed()
    {
        var s = new Scenario();
        await s.SeedAsync();

        var result = await s.Service().InformAsync(s.Request(), "tester");

        Assert.Equal(s.ReturnKey, result.Key);
        var saved = await s.ReloadAsync();
        Assert.Equal("000198238", saved.TaxDocumentNumber); // formato da NF-e própria (revisão final A-M1)
        Assert.Equal("1", saved.TaxDocumentSeries);
        Assert.Equal(Key, saved.ChaveNFe);
        Assert.Equal(Issue, saved.TaxDocumentIssueDate);
        Assert.True(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal(SalesReturnTaxDocumentState.Informed, SalesReturnTaxDocument.StateOf(saved));
        Assert.False(SalesReturnTaxDocument.IsPending(saved));
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Single(s.Erp.Registered);
    }

    [Fact]
    public async Task Informing_a_rejected_return_is_allowed()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.NfeStatus = NfeStatus.Rejected);

        await s.Service().InformAsync(s.Request(), "tester");

        Assert.True((await s.ReloadAsync()).TaxDocumentIssuedByThirdParty);
    }

    /// <summary>
    /// Revisão final A-M1: número e série gravados no formato da NF-e própria (9 dígitos; série sem zeros à esquerda),
    /// mesmo digitados com zeros a mais pela API — "0000198238" passava no TryParse e estourava o VARCHAR(9) com 500.
    /// </summary>
    [Fact]
    public async Task Number_and_series_are_stored_in_the_own_nfe_format()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service().InformAsync(s.Request(number: "0000198238", series: "001"), "tester");

        var saved = await s.ReloadAsync();
        Assert.Equal("000198238", saved.TaxDocumentNumber);
        Assert.Equal("1", saved.TaxDocumentSeries);
        Assert.Equal("000198238", Assert.Single(s.Erp.Registered).Number);
    }

    [Theory]
    [InlineData("1198238000", "1", SalesReturnInformTaxDocumentService.NumberLengthMessage)]
    [InlineData("198238", "1001", SalesReturnInformTaxDocumentService.SeriesLengthMessage)]
    [InlineData("198 238", "1", SalesReturnInformTaxDocumentService.NumberSeriesMessage)]
    [InlineData("+198238", "1", SalesReturnInformTaxDocumentService.NumberSeriesMessage)]
    public async Task Number_or_series_too_long_or_not_digits_is_refused(string number, string series, string message)
    {
        var s = new Scenario();
        await s.SeedAsync();

        await AssertRefusedAsync(s, s.Request(number: number, series: series), message);
    }

    /// <summary>
    /// Revisão final A-I2 (decisão (a)): NF-e própria rejeitada que guardou o número reservado da série própria (rejeição
    /// da SEFAZ ou da validação local: número e cNF ficam no documento). Informar por cima sobrescreveria o número e
    /// nenhum documento o guardaria mais — buraco na numeração que a inutilização (por documento) não alcança.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejected_return_holding_its_reserved_number_is_refused(bool withRandomCode)
    {
        var s = new Scenario();
        await s.SeedAsync(r =>
        {
            r.NfeStatus = NfeStatus.Rejected;
            r.TaxDocumentNumber = "000000045";
            r.TaxDocumentSeries = "1";
            r.NfeRandomCode = withRandomCode ? "12345678" : null;
        });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().InformAsync(s.Request(), "tester"));

        Assert.Equal(SalesReturnInformTaxDocumentService.ReservedNumberMessage, ex.Message);
        var saved = await s.ReloadAsync();
        Assert.Equal("000000045", saved.TaxDocumentNumber);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Null(saved.ChaveNFe);
        Assert.Empty(s.Erp.Registered);
    }

    [Fact]
    public async Task Return_with_a_reserved_number_not_yet_sent_is_refused()
    {
        // cNF gravado sem situação (queda entre a reserva e a assinatura): o número também já é da emissão.
        var s = new Scenario();
        await s.SeedAsync(r =>
        {
            r.TaxDocumentNumber = "000000046";
            r.TaxDocumentSeries = "1";
            r.NfeRandomCode = "87654321";
        });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().InformAsync(s.Request(), "tester"));

        Assert.Equal(SalesReturnInformTaxDocumentService.ReservedNumberMessage, ex.Message);
        Assert.Empty(s.Erp.Registered);
    }

    /// <summary>
    /// NF-e própria denegada, cancelada ou inutilizada (GAC-1226 T6 F2): o número dela continua declarado como NF-e da
    /// empresa no SPED e o documento fica fora dos livros; a nota do cliente vai numa devolução nova.
    /// </summary>
    [Theory]
    [InlineData(NfeStatus.Denied)]
    [InlineData(NfeStatus.Cancelled)]
    [InlineData(NfeStatus.Voided)]
    public async Task Return_whose_own_nfe_was_denied_cancelled_or_voided_is_refused(NfeStatus nfe)
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.NfeStatus = nfe);

        await AssertRefusedAsync(s, s.Request(), SalesReturnInformTaxDocumentService.VoidNfeMessage);
    }

    [Fact]
    public async Task Not_a_tracked_return_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.IsNfeReturn = false);

        await AssertRefusedAsync(s, s.Request(), "Este documento não é uma devolução com nota a informar.");
    }

    [Fact]
    public async Task Missing_document_is_not_found()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await Assert.ThrowsAsync<NotFoundException>(() =>
            s.Service().InformAsync(s.Request() with { SalesInvoiceKey = Guid.NewGuid() }, "tester"));
    }

    [Fact]
    public async Task Pending_return_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.InvoiceStatus = InvoiceStatus.Pending);

        await AssertRefusedAsync(s, s.Request(), "Confirme a devolução antes de informar a nota.");
    }

    [Fact]
    public async Task Authorized_nfe_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.NfeStatus = NfeStatus.Authorized);

        await AssertRefusedAsync(s, s.Request(), "Esta devolução já tem NF-e emitida.");
    }

    [Fact]
    public async Task Processing_nfe_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.NfeStatus = NfeStatus.Processing);

        await AssertRefusedAsync(s, s.Request(), "A NF-e desta devolução está em processamento.");
    }

    [Fact]
    public async Task Already_informed_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync(r => { r.TaxDocumentIssuedByThirdParty = true; r.ChaveNFe = Key; });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().InformAsync(s.Request(), "tester"));

        Assert.Equal("Esta devolução já tem a nota do cliente informada.", ex.Message);
        Assert.Empty(s.Erp.Registered);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("3526111173597500026555001000198238113856001A")]
    public async Task Key_without_44_digits_is_refused(string key)
    {
        var s = new Scenario();
        await s.SeedAsync();

        await AssertRefusedAsync(s, s.Request(key: key), "A chave de acesso deve ter 44 dígitos.");
    }

    [Fact]
    public async Task Key_with_spaces_is_normalized_to_digits()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service().InformAsync(s.Request(key: "3526 1111 7359 7500 0265 5500 1000 1982 3811 3856 0012"), "tester");

        Assert.Equal(Key, (await s.ReloadAsync()).ChaveNFe);
    }

    [Fact]
    public async Task Wrong_check_digit_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await AssertRefusedAsync(s, s.Request(key: Key[..43] + "3"),
            "Chave de acesso inválida: dígito verificador não confere.");
    }

    [Fact]
    public async Task Model_other_than_55_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync();
        var key = WithValidCheckDigit(Key[..20] + "65" + Key[22..43]);

        await AssertRefusedAsync(s, s.Request(key: key), "A chave de acesso não é de uma NF-e (modelo 55).");
    }

    [Theory]
    [InlineData("198239", "1")]
    [InlineData("198238", "2")]
    [InlineData("abc", "1")]
    public async Task Number_or_series_not_matching_the_key_is_refused(string number, string series)
    {
        var s = new Scenario();
        await s.SeedAsync();

        await AssertRefusedAsync(s, s.Request(number, series),
            "O número e a série informados não conferem com a chave de acesso.");
    }

    [Fact]
    public async Task Number_with_leading_zeros_matches_the_key()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service().InformAsync(s.Request("000198238", "001"), "tester");

        Assert.True((await s.ReloadAsync()).TaxDocumentIssuedByThirdParty);
    }

    [Fact]
    public async Task Issuer_other_than_the_customer_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await AssertRefusedAsync(s, s.Request(), "A chave de acesso não é de uma nota emitida pelo cliente desta devolução.",
            s.Service(customerTaxId: "11.222.333/0001-81"));
    }

    [Fact]
    public async Task Customer_cnpj_with_punctuation_matches()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service(customerTaxId: "11.735.975/0002-65").InformAsync(s.Request(), "tester");

        Assert.True((await s.ReloadAsync()).TaxDocumentIssuedByThirdParty);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123.456.789-09")]
    public async Task Customer_without_cnpj_skips_the_issuer_check(string? taxId)
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service(customerTaxId: taxId).InformAsync(s.Request(), "tester");

        Assert.True((await s.ReloadAsync()).TaxDocumentIssuedByThirdParty);
    }

    [Fact]
    public async Task Unknown_customer_skips_the_issuer_check()
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service(knownCustomer: false).InformAsync(s.Request(), "tester");

        Assert.True((await s.ReloadAsync()).TaxDocumentIssuedByThirdParty);
    }

    [Theory]
    [InlineData("2026-11-21")] // depois de hoje (20/11)
    [InlineData("2026-10-31")] // antes da venda de origem (01/11)
    public async Task Issue_date_in_the_future_or_before_the_origin_sale_is_refused(string date)
    {
        var s = new Scenario();
        await s.SeedAsync();

        // Rodada residual R6: a recusa diz a regra (antes só "Data de emissão inválida.").
        await AssertRefusedAsync(s, s.Request(issueDate: DateTime.Parse(date)),
            "A data de emissão não pode ser anterior à data da nota de origem (01/11/2026) nem posterior a hoje.");
    }

    [Fact]
    public async Task Issue_date_in_the_future_without_an_origin_says_only_the_today_rule()
    {
        var s = new Scenario();
        await s.SeedAsync(r => r.SalesInvoiceOriginKey = null);

        await AssertRefusedAsync(s, s.Request(issueDate: new DateTime(2026, 11, 21)),
            "A data de emissão não pode ser posterior a hoje.");
    }

    [Theory]
    [InlineData("2026-11-01")]
    [InlineData("2026-11-20")]
    public async Task Issue_date_on_the_boundaries_is_accepted(string date)
    {
        var s = new Scenario();
        await s.SeedAsync();

        await s.Service().InformAsync(s.Request(issueDate: DateTime.Parse(date)), "tester");

        Assert.Equal(DateTime.Parse(date), (await s.ReloadAsync()).TaxDocumentIssueDate);
    }

    [Fact]
    public async Task Key_used_by_another_sales_document_is_refused_with_its_number()
    {
        var s = new Scenario();
        await s.SeedAsync();
        s.Db.Context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "X", InvoiceNumber = "S99", InvoiceStatus = InvoiceStatus.Confirmed, ChaveNFe = Key,
        });
        await s.Db.SaveChangesAsync();

        await AssertRefusedAsync(s, s.Request(), "Esta chave de acesso já está em outro documento (S99).");
    }

    [Fact]
    public async Task Key_used_by_a_purchase_document_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync();
        s.Db.Context.PurchaseInvoices.Add(new PurchaseInvoice
        {
            Key = Guid.NewGuid(), CardCode = "F", InvoiceNumber = "E77", InvoiceStatus = InvoiceStatus.Confirmed, ChaveNFe = Key,
        });
        await s.Db.SaveChangesAsync();

        await AssertRefusedAsync(s, s.Request(), "Esta chave de acesso já está em outro documento (E77).");
    }

    [Fact]
    public async Task Key_used_only_by_a_cancelled_document_is_accepted()
    {
        var s = new Scenario();
        await s.SeedAsync();
        s.Db.Context.SalesInvoices.Add(new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "X", InvoiceNumber = "S98", InvoiceStatus = InvoiceStatus.Cancelled, ChaveNFe = Key,
        });
        await s.Db.SaveChangesAsync();

        await s.Service().InformAsync(s.Request(), "tester");

        Assert.True((await s.ReloadAsync()).TaxDocumentIssuedByThirdParty);
    }

    [Fact]
    public async Task Erp_failure_saves_nothing()
    {
        var s = new Scenario { Erp = new FakeErpTaxDocument { Failure = new DefaultException("O SAP recusou.") } };
        await s.SeedAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().InformAsync(s.Request(), "tester"));

        Assert.Equal("O SAP recusou.", ex.Message);
        var saved = await s.ReloadAsync();
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Null(saved.ChaveNFe);
        Assert.Null(saved.TaxDocumentNumber);
        Assert.Null(saved.TaxDocumentSeries);
        Assert.Null(saved.TaxDocumentIssueDate);
    }

    [Fact]
    public async Task Removing_returns_the_return_to_pending_and_clears_the_five_fields()
    {
        var s = new Scenario();
        await s.SeedAsync();
        await s.Service().InformAsync(s.Request(), "tester");

        await s.Service().RemoveAsync(s.ReturnKey, "tester");

        var saved = await s.ReloadAsync();
        Assert.Null(saved.TaxDocumentNumber);
        Assert.Null(saved.TaxDocumentSeries);
        Assert.Null(saved.ChaveNFe);
        Assert.Null(saved.TaxDocumentIssueDate);
        Assert.False(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal(SalesReturnTaxDocumentState.Pending, SalesReturnTaxDocument.StateOf(saved));
        Assert.True(SalesReturnTaxDocument.IsPending(saved));
    }

    [Fact]
    public async Task Removing_is_refused_when_the_erp_does_not_allow_it()
    {
        var s = new Scenario { Erp = new FakeErpTaxDocument(allowsRemoval: false) };
        await s.SeedAsync(r =>
        {
            r.TaxDocumentIssuedByThirdParty = true; r.ChaveNFe = Key; r.TaxDocumentNumber = "198238";
            r.TaxDocumentSeries = "1"; r.TaxDocumentIssueDate = Issue;
        });

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().RemoveAsync(s.ReturnKey, "tester"));

        Assert.Equal("A nota informada não pode ser removida: cancele a nota de crédito no SAP.", ex.Message);
        var saved = await s.ReloadAsync();
        Assert.True(saved.TaxDocumentIssuedByThirdParty);
        Assert.Equal(Key, saved.ChaveNFe);
    }

    [Fact]
    public async Task Removing_a_return_without_informed_note_is_refused()
    {
        var s = new Scenario();
        await s.SeedAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => s.Service().RemoveAsync(s.ReturnKey, "tester"));

        Assert.Equal("Esta devolução não tem nota informada.", ex.Message);
    }

    [Fact]
    public void Null_erp_allows_removal() => Assert.True(new NullSalesReturnErpTaxDocument().AllowsRemoval);

    /// <summary>Recalcula o DV da chave de 43 dígitos (mesma regra do validador, escrita à parte).</summary>
    private static string WithValidCheckDigit(string first43)
    {
        var sum = 0;
        var weight = 2;
        for (var i = 42; i >= 0; i--)
        {
            sum += (first43[i] - '0') * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }
        var rest = sum % 11;
        return first43 + (rest < 2 ? 0 : 11 - rest);
    }
}
