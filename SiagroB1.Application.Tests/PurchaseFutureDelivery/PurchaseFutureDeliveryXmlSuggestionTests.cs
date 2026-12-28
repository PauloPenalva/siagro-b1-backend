using Microsoft.EntityFrameworkCore;
using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.StorageDeposits;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Web.ODataConfig;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>GAC-1226 parte B, tarefa 3: o XML do fornecedor sugere o papel de entrega futura e a NF mãe.</summary>
public class PurchaseFutureDeliveryXmlSuggestionTests
{
    private const string WarehouseCnpj = "11222333000181";
    private const string StorageRemittanceKey = "35261011222333000181550010000001231000001230";

    // --- caracterização: a remessa de armazenagem (LinkStorageRemittancesAsync) fica como estava ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Storage_return_draft_stays_the_same(bool withFutureDelivery)
    {
        var db = TestDb.CreateUnitOfWork();
        var seed = await StorageDepositSeed.CreateAsync(db);
        var remittance = await seed.AddRemittanceAsync(1000m);
        remittance.ChaveNFe = StorageRemittanceKey;
        await db.SaveChangesAsync();
        var partners = new FakeBusinessPartnerService(
            names: new() { [StorageDepositSeed.Warehouse] = "ARMAZEM TERCEIRO" },
            taxIds: new() { [StorageDepositSeed.Warehouse] = WarehouseCnpj });
        var xml = SupplierNfeXml.Bytes(SupplierNfeXml.BuildReturn(WarehouseCnpj, [StorageRemittanceKey],
            SupplierNfeXml.Det(1, "GRAO-01", "SOJA DO ARMAZEM", 1000m, 2m, SupplierNfeXml.Icms51(2000m), cfop: "5906")));

        var rules = withFutureDelivery
            ? new PurchaseFutureDeliveryRules(db, TestConfiguration.Erp("SAPB1"), partners)
            : null;

        var draft = await new PurchaseInvoicesImportXmlService(partners, db, rules).ExecuteAsync(xml, "retorno.xml");

        var item = Assert.Single(draft.Items);
        Assert.Equal(remittance.Items.Single().Key, item.SalesInvoiceItemKey);
        Assert.Equal("000000123", item.RemittanceNumber);
        Assert.Equal("SOJA", item.ItemCode);
        Assert.Equal(remittance.Items.Single().ItemName, item.ItemName);
        Assert.Equal("KG", item.UnitOfMeasureCode);
        Assert.Equal(1000m, item.Quantity);
        Assert.Equal(2m, item.UnitPrice);
    }

    // --- sugestão ---

    private const string SupplierCnpj = "12ABC34501DE35";
    private const string BranchCnpj = "11.444.777/0001-61";
    private const string MotherKey = "35261012ABC34501DE35550010000009001000009001";
    private const string SecondKey = "35261012ABC34501DE35550010000009011000009012";

    private static byte[] Xml(string[] cfops, string[]? referencedKeys = null, string recipient = "11444777000161") =>
        SupplierNfeXml.Bytes(SupplierNfeXml.BuildReturn(SupplierCnpj, referencedKeys ?? [],
                cfops.Select((cfop, i) => SupplierNfeXml.Det(i + 1, Seed.Product, "SOJA", 1000m, 2m,
                    SupplierNfeXml.Icms51(2000m), cfop: cfop)).ToArray())
            .Replace("</emit>", $"</emit><dest><CNPJ>{recipient}</CNPJ></dest>"));

    private static async Task<Seed> SeedAsync()
    {
        var seed = await Seed.CreateAsync();
        seed.Db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", TaxId = BranchCnpj });
        await seed.Db.SaveChangesAsync();
        return seed;
    }

    private static Task<PurchaseInvoiceDraftDto> ImportAsync(Seed seed, byte[] xml) =>
        new PurchaseInvoicesImportXmlService(seed.Partners, seed.Db, seed.Rules()).ExecuteAsync(xml, "nota.xml");

    private static Task<PurchaseInvoice> AddMotherAsync(Seed seed, string key = MotherKey,
        InvoiceStatus status = InvoiceStatus.Confirmed, Action<PurchaseInvoice>? change = null) =>
        seed.AddMotherAsync(status, change: i =>
        {
            i.ChaveNFe = key;
            change?.Invoke(i);
        });

    private static void AssertSuggestion(PurchaseInvoiceDraftDto draft, PurchaseFutureDeliveryRole role,
        PurchaseInvoice? mother = null)
    {
        Assert.Equal(role, draft.FutureDeliveryRole);
        Assert.Equal(mother?.Key, draft.FutureDeliveryMotherKey);
        Assert.Equal(mother?.TaxDocumentNumber, draft.FutureDeliveryMotherNumber);
    }

    [Fact]
    public async Task Lines_carry_the_xml_cfop()
    {
        var seed = await SeedAsync();

        var draft = await ImportAsync(seed, Xml(["5922", "5102"]));

        Assert.Equal(["5922", "5102"], draft.Items.Select(i => i.Cfop));
    }

    [Theory]
    [InlineData("5922")]
    [InlineData("6922")]
    public async Task All_lines_of_mother_cfop_suggest_mother(string cfop)
    {
        var seed = await SeedAsync();

        AssertSuggestion(await ImportAsync(seed, Xml([cfop, cfop])), Mother);
    }

    [Fact]
    public async Task Remittance_brings_the_referenced_mother_of_the_same_branch()
    {
        var seed = await SeedAsync();
        var mother = await AddMotherAsync(seed);

        AssertSuggestion(await ImportAsync(seed, Xml(["5117", "5117"], [new string('9', 44), MotherKey])), Remittance, mother);
    }

    [Fact]
    public async Task First_referenced_key_in_xml_order_wins()
    {
        var seed = await SeedAsync();
        await AddMotherAsync(seed);
        var second = await AddMotherAsync(seed, SecondKey);

        AssertSuggestion(await ImportAsync(seed, Xml(["6116"], [SecondKey, MotherKey])), Remittance, second);
    }

    [Fact]
    public async Task Pending_mother_does_not_hide_the_confirmed_one_of_a_later_reference()
    {
        var seed = await SeedAsync();
        await AddMotherAsync(seed, status: InvoiceStatus.Pending);
        var confirmed = await AddMotherAsync(seed, SecondKey);

        AssertSuggestion(await ImportAsync(seed, Xml(["5117"], [MotherKey, SecondKey])), Remittance, confirmed);
    }

    [Fact]
    public async Task Mother_without_tax_number_shows_the_document_number()
    {
        var seed = await SeedAsync();
        var mother = await AddMotherAsync(seed, change: i => i.TaxDocumentNumber = null);

        var draft = await ImportAsync(seed, Xml(["5117"], [MotherKey]));

        Assert.Equal(mother.Key, draft.FutureDeliveryMotherKey);
        Assert.Equal(mother.InvoiceNumber, draft.FutureDeliveryMotherNumber);
    }

    public static TheoryData<string, Action<PurchaseInvoice>> NotTheMother => new()
    {
        { "cancelada", i => i.InvoiceStatus = InvoiceStatus.Cancelled },
        // Gravar a remessa com mãe não confirmada é recusado: sugerir levaria o usuário à recusa.
        { "pendente", i => i.InvoiceStatus = InvoiceStatus.Pending },
        { "outra filial", i => i.BranchCode = "02" },
        { "sem o papel", i => i.FutureDeliveryRole = None },
        { "é remessa", i => i.FutureDeliveryRole = Remittance },
        { "outra chave", i => i.ChaveNFe = SecondKey },
    };

    [Theory]
    [MemberData(nameof(NotTheMother))]
    public async Task Remittance_without_a_matching_mother_comes_without_it(string _, Action<PurchaseInvoice> change)
    {
        var seed = await SeedAsync();
        await AddMotherAsync(seed, change: change);

        AssertSuggestion(await ImportAsync(seed, Xml(["5117"], [MotherKey])), Remittance);
    }

    [Fact]
    public async Task Recipient_that_is_no_branch_gets_the_role_but_no_mother()
    {
        var seed = await SeedAsync();
        await AddMotherAsync(seed);

        AssertSuggestion(await ImportAsync(seed, Xml(["5117"], [MotherKey], recipient: "99999999000199")), Remittance);
    }

    [Theory]
    [InlineData("5922,5117")]
    [InlineData("5117,5102")]
    [InlineData("5102")]
    public async Task Mixed_or_other_cfops_suggest_nothing(string cfops)
    {
        var seed = await SeedAsync();
        await AddMotherAsync(seed);

        AssertSuggestion(await ImportAsync(seed, Xml(cfops.Split(','), [MotherKey])), None);
    }

    [Theory]
    [InlineData("5922")]
    [InlineData("5117")]
    public async Task Producer_with_counter_note_gets_no_suggestion(string cfop)
    {
        var seed = await SeedAsync();
        await AddMotherAsync(seed);
        seed.Producer = true;

        AssertSuggestion(await ImportAsync(seed, Xml([cfop], [MotherKey])), None);
    }

    [Fact]
    public async Task Complement_nfe_gets_no_suggestion()
    {
        var seed = await SeedAsync();
        var xml = System.Text.Encoding.UTF8.GetString(Xml(["5922"])).Replace("<serie>1</serie>", "<serie>1</serie><finNFe>2</finNFe>");

        AssertSuggestion(await ImportAsync(seed, SupplierNfeXml.Bytes(xml)), None);
    }

    [Theory]
    [InlineData("5922")]
    [InlineData("5117")]
    public async Task Switched_off_or_standalone_suggests_nothing(string cfop)
    {
        var off = await SeedAsync();
        await AddMotherAsync(off);
        await off.TurnOffAsync();
        AssertSuggestion(await ImportAsync(off, Xml([cfop], [MotherKey])), None);

        var standalone = await SeedAsync();
        await AddMotherAsync(standalone);
        standalone.Erp = "STANDALONE";
        AssertSuggestion(await ImportAsync(standalone, Xml([cfop], [MotherKey])), None);
    }

    /// <summary>O InMemory esconde LINQ que não traduz: o filtro tem de ir para o SQL.</summary>
    [Fact]
    public void Mother_by_access_key_query_translates_to_sql()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

        var sql = PurchaseFutureDeliveryRules.MothersByAccessKeys(context, ["01"], [MotherKey, SecondKey]).ToQueryString();
        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

        Assert.Contains("[BranchCode]", where);
        Assert.Contains("[ChaveNFe]", where);
        Assert.Contains("[FutureDeliveryRole] = ", where);
        Assert.Contains("[InvoiceStatus] = ", where);
    }

    /// <summary>Adoção: a mãe pelo DocEntry da nota do SAP, com o predicado do índice único filtrado.</summary>
    [Fact]
    public void Mother_by_sap_note_query_translates_to_sql()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

        var sql = PurchaseFutureDeliveryRules.MothersBySapDocEntries(context, [600, 601]).ToQueryString();
        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

        Assert.Contains("[SapDocEntry] IS NOT NULL", where);
        Assert.Contains("[SapDocEntry] IN (", where);
        Assert.Contains("[InvoiceStatus] <> ", where);
        Assert.Contains("[IsNfeReturn] = ", where);
        Assert.Contains("[FutureDeliveryRole] = ", where);
        Assert.DoesNotContain("[BranchCode]", where);
    }

    /// <summary>A action responde pelo EDM: propriedade fora dele não chega à tela.</summary>
    [Fact]
    public void Draft_edm_exposes_the_suggestion()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();
        var types = builder.GetEdmModel().SchemaElements.OfType<IEdmStructuredType>().ToList();
        IEdmStructuredType Type<T>() => types.Single(t => ((IEdmSchemaElement)t).Name == typeof(T).Name);

        var draft = Type<PurchaseInvoiceDraftDto>();
        var role = draft.FindProperty(nameof(PurchaseInvoiceDraftDto.FutureDeliveryRole));
        Assert.True(role?.Type.IsEnum());
        Assert.NotNull(draft.FindProperty(nameof(PurchaseInvoiceDraftDto.FutureDeliveryMotherKey)));
        Assert.NotNull(draft.FindProperty(nameof(PurchaseInvoiceDraftDto.FutureDeliveryMotherNumber)));
        Assert.NotNull(Type<PurchaseInvoiceDraftItemDto>().FindProperty(nameof(PurchaseInvoiceDraftItemDto.Cfop)));
    }
}
