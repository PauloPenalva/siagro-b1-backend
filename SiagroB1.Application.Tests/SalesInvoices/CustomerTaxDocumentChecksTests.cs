using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>As conferências da nota do cliente (GAC-1226 parte B, tarefa 1), uma por regra, com os textos de hoje.</summary>
public class CustomerTaxDocumentChecksTests
{
    // Chave real: DV ok, modelo 55, série 1, número 198238, CNPJ emitente 11735975000265.
    private const string Key = "35261111735975000265550010001982381138560012";
    private const string CustomerCnpj = "11735975000265";
    private const string CardCode = "C0001";
    private const string DateMessage = "Data fora do intervalo.";
    private static readonly DateTime Issue = new(2026, 11, 10);

    private sealed class FixedClock(DateTime today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(today.Date.AddHours(15), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static CustomerTaxDocumentChecks Checks(UnitOfWork db, string? taxId = CustomerCnpj) =>
        new(db,
            new FakeBusinessPartnerService(names: new() { [CardCode] = "Cliente" },
                taxIds: taxId is null ? new() : new() { [CardCode] = taxId }),
            new FixedClock(new DateTime(2026, 11, 20)));

    private static CustomerTaxDocument Doc(string? key = Key, string? number = "198238", string? series = "1",
        DateTime? issue = null, DateTime? earliest = null, Guid? ignore = null) =>
        new(CardCode, key, number, series, issue ?? Issue, earliest, DateMessage, ignore);

    private static async Task RefusedAsync(CustomerTaxDocument doc, string message, UnitOfWork? db = null)
    {
        db ??= TestDb.CreateUnitOfWork();
        var ex = await Assert.ThrowsAsync<DefaultException>(() => Checks(db).EnsureAsync(doc));
        Assert.Equal(message, ex.Message);
    }

    [Theory]
    [InlineData("3526111173597500026555001000198238113856001")]
    [InlineData("3526111173597500026555001000198238113856001X2")]
    [InlineData(null)]
    public Task Key_must_have_44_digits(string? key) =>
        RefusedAsync(Doc(key: key), "A chave de acesso deve ter 44 dígitos.");

    [Fact]
    public Task Key_check_digit_must_match() =>
        RefusedAsync(Doc(key: Key[..43] + "1"), "Chave de acesso inválida: dígito verificador não confere.");

    [Fact]
    public Task Key_must_be_model_55()
    {
        var body = Key[..20] + "65" + Key[22..43];
        return RefusedAsync(Doc(key: body + CheckDigit(body)), "A chave de acesso não é de uma NF-e (modelo 55).");
    }

    [Fact]
    public Task Number_and_series_must_match_the_key() =>
        RefusedAsync(Doc(number: "198239"), "O número e a série informados não conferem com a chave de acesso.");

    [Fact]
    public Task Issuer_must_be_the_customer() =>
        RefusedAsync(Doc(), "A chave de acesso não é de uma nota emitida pelo cliente desta devolução.",
            db: null, taxId: "99999999000199");

    [Fact]
    public async Task Issue_date_after_today_is_refused() =>
        await RefusedAsync(Doc(issue: new DateTime(2026, 11, 21)), DateMessage);

    [Fact]
    public async Task Issue_date_before_the_earliest_is_refused() =>
        await RefusedAsync(Doc(earliest: new DateTime(2026, 11, 11)), DateMessage);

    [Fact]
    public async Task Issue_date_on_the_limits_passes()
    {
        var db = TestDb.CreateUnitOfWork();
        await Checks(db).EnsureAsync(Doc(issue: Issue, earliest: Issue));
        await Checks(db).EnsureAsync(Doc(issue: new DateTime(2026, 11, 20)));
    }

    [Fact]
    public async Task Key_in_a_live_sale_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(new SalesInvoice
            { Key = Guid.NewGuid(), CardCode = CardCode, InvoiceNumber = "V9", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Confirmed });
        await db.SaveChangesAsync();
        await RefusedAsync(Doc(), "Esta chave de acesso já está em outro documento (V9).", db);
    }

    [Fact]
    public async Task Key_in_a_live_purchase_is_refused()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.PurchaseInvoices.Add(new PurchaseInvoice
            { Key = Guid.NewGuid(), CardCode = CardCode, InvoiceNumber = "E7", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Confirmed });
        await db.SaveChangesAsync();
        await RefusedAsync(Doc(), "Esta chave de acesso já está em outro documento (E7).", db);
    }

    [Fact]
    public async Task Key_in_a_cancelled_document_passes()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.Add(new SalesInvoice
            { Key = Guid.NewGuid(), CardCode = CardCode, InvoiceNumber = "V9", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Cancelled });
        db.Context.PurchaseInvoices.Add(new PurchaseInvoice
            { Key = Guid.NewGuid(), CardCode = CardCode, InvoiceNumber = "E7", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Cancelled });
        await db.SaveChangesAsync();
        await Checks(db).EnsureAsync(Doc());
    }

    [Fact]
    public async Task Ignored_invoice_is_not_another_document()
    {
        var db = TestDb.CreateUnitOfWork();
        var own = Guid.NewGuid();
        db.Context.SalesInvoices.Add(new SalesInvoice
            { Key = own, CardCode = CardCode, InvoiceNumber = "D1", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Confirmed });
        await db.SaveChangesAsync();
        await Checks(db).EnsureAsync(Doc(ignore: own));
        await RefusedAsync(Doc(ignore: Guid.NewGuid()), "Esta chave de acesso já está em outro documento (D1).", db);
    }

    [Fact]
    public async Task Result_is_normalized()
    {
        var db = TestDb.CreateUnitOfWork();
        var spaced = string.Join(' ', Enumerable.Range(0, 11).Select(i => Key.Substring(i * 4, 4)));
        var dotted = Key[..20] + "." + Key[20..];

        var result = await Checks(db).EnsureAsync(Doc(key: spaced, number: "000198238", series: "001"));
        Assert.Equal(new CheckedCustomerTaxDocument(Key, "000198238", "1"), result);
        Assert.Equal(Key, (await Checks(db).EnsureAsync(Doc(key: dotted))).AccessKey);
    }

    [Fact]
    public async Task Number_is_formatted_with_nine_digits_and_series_without_leading_zeros()
    {
        // Chave com número 1234 e série 7: o formato gravado é "000001234" e "7".
        var body = "3526" + "11" + CustomerCnpj + "55" + "007" + "000001234" + "1" + "13856001";
        var key = body + CheckDigit(body);
        var result = await Checks(TestDb.CreateUnitOfWork()).EnsureAsync(Doc(key: key, number: "1234", series: "007"));
        Assert.Equal("000001234", result.Number);
        Assert.Equal("7", result.Series);
    }

    /// <summary>
    /// Só a unicidade da chave (GAC-1226 parte B, correção da tarefa 6): a devolução do cliente a refaz dentro da
    /// transação, depois da trava da chave. Saída viva, depois entrada viva; o próprio documento não conta.
    /// </summary>
    [Fact]
    public async Task Access_key_not_used_check_alone_refuses_live_documents_and_ignores_the_own_one()
    {
        var db = TestDb.CreateUnitOfWork();
        var own = Guid.NewGuid();
        db.Context.SalesInvoices.Add(new SalesInvoice
            { Key = own, CardCode = CardCode, InvoiceNumber = "D1", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Confirmed });
        db.Context.PurchaseInvoices.Add(new PurchaseInvoice
            { Key = Guid.NewGuid(), CardCode = CardCode, InvoiceNumber = "E7", ChaveNFe = Key, InvoiceStatus = InvoiceStatus.Confirmed });
        await db.SaveChangesAsync();

        var sale = await Assert.ThrowsAsync<DefaultException>(() => Checks(db).EnsureAccessKeyNotUsedAsync(Key));
        Assert.Equal("Esta chave de acesso já está em outro documento (D1).", sale.Message);
        var purchase = await Assert.ThrowsAsync<DefaultException>(() => Checks(db).EnsureAccessKeyNotUsedAsync(Key, own));
        Assert.Equal("Esta chave de acesso já está em outro documento (E7).", purchase.Message);
        await Checks(db).EnsureAccessKeyNotUsedAsync(Key[..43] + "0");
    }

    /// <summary>
    /// Número e série da nota do cliente (S-1 da conferência real no SAP de teste): só conta a nota emitida pelo MESMO
    /// cliente, em documento não cancelado. A nota nossa com o mesmo número (outra numeração) e a de outro cliente, não.
    /// </summary>
    [Fact]
    public async Task Customer_number_check_refuses_only_a_live_note_of_the_same_customer()
    {
        var checkedDocument = new CheckedCustomerTaxDocument(Key, "000198238", "1");
        SalesInvoice Note(string invoiceNumber, string cardCode, InvoiceStatus status, bool byCustomer) => new()
        {
            Key = Guid.NewGuid(), CardCode = cardCode, InvoiceNumber = invoiceNumber, InvoiceStatus = status,
            TaxDocumentNumber = "000198238", TaxDocumentSeries = "1", TaxDocumentIssuedByThirdParty = byCustomer,
        };

        var db = TestDb.CreateUnitOfWork();
        db.Context.SalesInvoices.AddRange(
            Note("D1", CardCode, InvoiceStatus.Cancelled, true),
            Note("D2", "C0002", InvoiceStatus.Confirmed, true),
            Note("D3", CardCode, InvoiceStatus.Confirmed, false));
        await db.SaveChangesAsync();
        await Checks(db).EnsureCustomerNumberNotUsedAsync(CardCode, checkedDocument);

        db.Context.SalesInvoices.Add(Note("D4", CardCode, InvoiceStatus.Pending, true));
        await db.SaveChangesAsync();
        var e = await Assert.ThrowsAsync<DefaultException>(
            () => Checks(db).EnsureCustomerNumberNotUsedAsync(CardCode, checkedDocument));
        Assert.Equal("Já existe uma nota do cliente com o número 000198238 e a série 1 registrada no documento D4. " +
                     "Confira o número informado.", e.Message);
    }

    private static Task RefusedAsync(CustomerTaxDocument doc, string message, UnitOfWork? db, string taxId)
    {
        db ??= TestDb.CreateUnitOfWork();
        return Assert.ThrowsAsync<DefaultException>(() => Checks(db, taxId).EnsureAsync(doc))
            .ContinueWith(t => Assert.Equal(message, t.Result.Message));
    }

    /// <summary>Dígito verificador módulo 11 da NF-e (pesos 2..9 da direita para a esquerda).</summary>
    private static string CheckDigit(string body43)
    {
        var sum = 0;
        var weight = 2;
        for (var i = body43.Length - 1; i >= 0; i--)
        {
            sum += (body43[i] - '0') * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }
        var rest = sum % 11;
        return (rest < 2 ? 0 : 11 - rest).ToString();
    }
}
