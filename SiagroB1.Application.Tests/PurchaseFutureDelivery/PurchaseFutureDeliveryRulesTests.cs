using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;
using Seed = SiagroB1.Application.Tests.PurchaseFutureDelivery.PurchaseFutureDeliverySeed;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>GAC-1226 parte B, tarefa 2: sugestão do papel, quem pode ter papel, qual NF mãe vale e a mãe com remessa viva.</summary>
public class PurchaseFutureDeliveryRulesTests
{
    private const string NotAllowed = "Este documento não pode ser NF mãe nem remessa de entrega futura.";
    private const string ProducerNotAvailable = "Entrega futura ainda não está disponível para NF de produtor rural com contranota.";
    private const string InvalidMother = "A NF mãe informada não é uma NF mãe confirmada deste fornecedor.";

    private static async Task RefusesAsync(string message, Func<Task> act) =>
        Assert.Equal(message, (await Assert.ThrowsAsync<DefaultException>(act)).Message);

    // --- sugestão pelo CFOP ---

    [Theory]
    [InlineData("5922", Mother)]
    [InlineData("6922", Mother)]
    [InlineData("5922,6922", Mother)]
    [InlineData("5116", Remittance)]
    [InlineData("5117", Remittance)]
    [InlineData("6116", Remittance)]
    [InlineData("6117,5116", Remittance)]
    [InlineData("5922,5117", None)]
    [InlineData("5922,5102", None)]
    [InlineData("5117,", None)]
    [InlineData("1116", None)]
    [InlineData("5102", None)]
    public void Xml_suggestion_needs_every_line_in_the_same_group(string cfops, PurchaseFutureDeliveryRole expected) =>
        Assert.Equal(expected, PurchaseFutureDeliveryRules.SuggestFromXml(cfops.Split(',')));

    [Theory]
    [InlineData(true, "1922", Mother)]
    [InlineData(true, "1117", Mother)]
    [InlineData(true, "", Mother)]
    [InlineData(false, "1116", Remittance)]
    [InlineData(false, "1117,2116,2117", Remittance)]
    [InlineData(false, "1117,1102", None)]
    [InlineData(false, "1922", None)]
    [InlineData(false, "5117", None)]
    public void Sap_suggestion_uses_the_reserve_flag_then_the_cfops(bool reserve, string cfops, PurchaseFutureDeliveryRole expected) =>
        Assert.Equal(expected, PurchaseFutureDeliveryRules.SuggestFromSap(reserve, cfops.Split(',')));

    [Fact]
    public void No_lines_suggest_nothing()
    {
        Assert.Equal(None, PurchaseFutureDeliveryRules.SuggestFromXml([]));
        Assert.Equal(None, PurchaseFutureDeliveryRules.SuggestFromSap(false, []));
        Assert.False(PurchaseFutureDeliveryCfops.IsMotherXml(null));
    }

    // --- quem pode ter papel ---

    public static TheoryData<string, Action<PurchaseInvoice>> ForbiddenDocuments => new()
    {
        { "devolução", i => i.InvoiceType = PurchaseInvoiceType.Return },
        { "complemento de valor", i => i.InvoiceType = PurchaseInvoiceType.ValueComplement },
        { "complemento de ICMS", i => i.InvoiceType = PurchaseInvoiceType.IcmsComplement },
        { "custódia pela natureza", i => i.CustodyRole = StorageCustodyRole.StorageEntry },
        { "custódia pelo romaneio", i => i.CustodyStorageTransactionKey = Guid.NewGuid() },
        { "CT-e", i => i.TaxDocumentKind = TaxDocumentKind.Cte },
        { "NFS-e", i => i.TaxDocumentKind = TaxDocumentKind.Nfse },
    };

    [Theory]
    [MemberData(nameof(ForbiddenDocuments))]
    public async Task These_documents_never_have_a_role(string _, Action<PurchaseInvoice> change)
    {
        var seed = await Seed.CreateAsync();
        foreach (var role in new[] { Mother, Remittance })
        {
            var invoice = Seed.Body(role);
            change(invoice);
            await RefusesAsync(NotAllowed, () => seed.Rules().EnsureRoleAllowedAsync(invoice));
        }

        var common = Seed.Body();
        change(common);
        await seed.Rules().EnsureRoleAllowedAsync(common);
    }

    [Fact]
    public async Task Producer_with_counter_note_has_no_role_but_stays_a_common_document()
    {
        var seed = await Seed.CreateAsync();
        seed.Producer = true;

        await RefusesAsync(ProducerNotAvailable, () => seed.Rules().EnsureRoleAllowedAsync(Seed.Body(Mother)));
        await RefusesAsync(ProducerNotAvailable, () => seed.Rules().EnsureRoleAllowedAsync(Seed.Body(Remittance)));
        await seed.Rules().EnsureRoleAllowedAsync(Seed.Body());
    }

    [Fact]
    public async Task Counter_note_itself_has_no_role()
    {
        var seed = await Seed.CreateAsync();
        var note = Seed.Body(Mother);
        note.ProducerInvoiceKey = Guid.NewGuid();

        await RefusesAsync(ProducerNotAvailable, () => seed.Rules().EnsureRoleAllowedAsync(note));
    }

    /// <summary>SAPB1 sem a regra do produtor é erro de montagem: responder "pode" daria papel à NF do produtor.</summary>
    [Fact]
    public async Task Sapb1_without_the_producer_rule_fails_loudly()
    {
        var seed = await Seed.CreateAsync();
        var rules = new PurchaseFutureDeliveryRules(seed.Db, TestConfiguration.Erp("SAPB1"), seed.Partners);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rules.EnsureRoleAllowedAsync(Seed.Body(Mother)));
    }

    // --- a NF mãe da remessa ---

    [Fact]
    public async Task Valid_mother_fills_the_origin_of_every_line()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var remittance = Seed.Body(Remittance, mother.Key, items: ["soja", Seed.Product]);

        await seed.Rules().EnsureMotherAsync(remittance);

        Assert.All(remittance.Items, l => Assert.Equal(mother.Items.Single().Key, l.PurchaseInvoiceItemOriginKey));
    }

    [Fact]
    public async Task Mother_of_another_branch_is_accepted()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(change: i => i.BranchCode = "02");

        await seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, mother.Key));
    }

    [Fact]
    public async Task Another_partner_code_with_the_same_tax_id_is_the_same_supplier()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(cardCode: Seed.SameTaxIdSupplier);

        await seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, mother.Key));
    }

    /// <summary>F0003 só difere numa letra do CNPJ alfanumérico: comparar só dígitos o aceitaria.</summary>
    [Theory]
    [InlineData(Seed.OtherSupplier)]
    [InlineData(Seed.NoTaxIdSupplier)]
    public async Task Mother_of_another_supplier_is_refused(string cardCode)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(cardCode: cardCode);

        await RefusesAsync(InvalidMother, () => seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, mother.Key)));
    }

    /// <summary>Dois códigos sem CNPJ/CPF não são "o mesmo" emitente; o mesmo código é.</summary>
    [Fact]
    public async Task Blank_tax_ids_only_match_by_the_partner_code()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(cardCode: Seed.NoTaxIdSupplier);

        await RefusesAsync(InvalidMother,
            () => seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, mother.Key, cardCode: "SEM-CADASTRO")));
        await seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, mother.Key, cardCode: Seed.NoTaxIdSupplier));
    }

    [Theory]
    [InlineData(None, InvoiceStatus.Confirmed)]
    [InlineData(Remittance, InvoiceStatus.Confirmed)]
    [InlineData(Mother, InvoiceStatus.Pending)]
    [InlineData(Mother, InvoiceStatus.Cancelled)]
    public async Task Only_a_confirmed_mother_is_accepted(PurchaseFutureDeliveryRole role, InvoiceStatus status)
    {
        var seed = await Seed.CreateAsync();
        var other = await seed.AddAsync(role, status);

        await RefusesAsync(InvalidMother, () => seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, other.Key)));
    }

    [Fact]
    public async Task Unknown_mother_is_refused()
    {
        var seed = await Seed.CreateAsync();

        await RefusesAsync(InvalidMother, () => seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, Guid.NewGuid())));
    }

    [Fact]
    public async Task Product_missing_in_the_mother_is_refused_by_name_and_number()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(change: i => i.TaxDocumentNumber = "139003");

        await RefusesAsync("O produto MILHO não consta na NF mãe nº 139003.",
            () => seed.Rules().EnsureMotherAsync(Seed.Body(Remittance, mother.Key, items: [Seed.Product, "MILHO"])));
    }

    /// <summary>
    /// Duas linhas do produto na mãe (a primeira na ordem do SAP, de chave 1, e a do cenário, de 30.000 kg): vale a de maior
    /// saldo em kg, não a de maior quantidade; no empate, a primeira.
    /// </summary>
    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(30_000, 0, true)]
    [InlineData(20_000, 5_000, false)]
    [InlineData(20_000, 10_000, true)]
    [InlineData(20_000, 15_000, true)]
    public async Task Several_lines_of_the_product_in_the_mother_use_the_one_with_the_largest_balance(decimal firstKg,
        decimal remittedOfTheOther, bool usesTheFirst)
    {
        var seed = await Seed.CreateAsync();
        var first = new Guid("00000000-0000-0000-0000-000000000001");
        var mother = await seed.AddMotherAsync();
        var other = mother.Items.Single().Key!.Value;
        seed.Db.Context.PurchaseInvoicesItems.Add(new PurchaseInvoiceItem
        {
            Key = first, PurchaseInvoiceKey = mother.Key, ItemCode = Seed.Product, UnitOfMeasureCode = "KG", Quantity = firstKg,
            UnitPrice = 2m,
        });
        await seed.Db.SaveChangesAsync();
        if (remittedOfTheOther > 0m)
            await seed.AddAsync(Remittance, mother: mother.Key, change: i =>
            {
                i.Items.Single().Quantity = remittedOfTheOther;
                i.Items.Single().PurchaseInvoiceItemOriginKey = other;
            });
        var remittance = Seed.Body(Remittance, mother.Key);

        await seed.Rules().EnsureMotherAsync(remittance);

        Assert.Equal(usesTheFirst ? first : other, remittance.Items.Single().PurchaseInvoiceItemOriginKey);
    }

    /// <summary>Mãe com as linhas dadas (produto, kg), de chaves 1, 2, 3… na ordem.</summary>
    private static async Task<(PurchaseInvoice Mother, List<Guid> Lines)> MotherWithLinesAsync(Seed seed,
        params (string Item, decimal Kg)[] lines)
    {
        var mother = await seed.AddMotherAsync();
        var context = seed.Db.Context;
        context.PurchaseInvoicesItems.RemoveRange(await context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == mother.Key).ToListAsync());
        var keys = lines.Select((_, i) => new Guid(i + 1, 0, 0, new byte[8])).ToList();
        context.PurchaseInvoicesItems.AddRange(lines.Select((l, i) => new PurchaseInvoiceItem
        {
            Key = keys[i], PurchaseInvoiceKey = mother.Key, ItemCode = l.Item, UnitOfMeasureCode = "KG", Quantity = l.Kg, UnitPrice = 2m,
        }));
        await seed.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
        return (mother, keys);
    }

    /// <summary>Remessa com linhas de SOJA dos kg dados, na ordem, cada uma com o ponteiro dado.</summary>
    private static PurchaseInvoice RemittanceOf(Guid mother, params (decimal Kg, Guid? Origin)[] lines)
    {
        var remittance = Seed.Body(Remittance, mother, items: lines.Select(_ => Seed.Product).ToArray());
        foreach (var (line, i) in remittance.Items.Select((l, i) => (l, i)))
        {
            line.Key = new Guid(100 + i, 0, 0, new byte[8]);
            (line.Quantity, line.PurchaseInvoiceItemOriginKey) = lines[i];
        }

        return remittance;
    }

    private static List<Guid?> Origins(PurchaseInvoice remittance) =>
        remittance.Items.OrderBy(l => l.Key).Select(l => l.PurchaseInvoiceItemOriginKey).ToList();

    [Fact]
    public async Task Valid_pointer_to_the_line_with_less_balance_is_kept()
    {
        var seed = await Seed.CreateAsync();
        var (mother, lines) = await MotherWithLinesAsync(seed, (Seed.Product, 100_000m), (Seed.Product, 50_000m));
        var remittance = RemittanceOf(mother.Key, (60_000m, lines[1]));

        await seed.Rules().EnsureMotherAsync(remittance);

        Assert.Equal([lines[1]], Origins(remittance));
    }

    [Fact]
    public async Task Pointer_to_another_mother_or_to_another_item_is_replaced()
    {
        var seed = await Seed.CreateAsync();
        var otherMother = await seed.AddMotherAsync();
        var (mother, lines) = await MotherWithLinesAsync(seed, ("MILHO", 900_000m), (Seed.Product, 50_000m), (Seed.Product, 100_000m));

        foreach (var wrong in new[] { otherMother.Items.Single().Key, lines[0], Guid.NewGuid() })
        {
            var remittance = RemittanceOf(mother.Key, (1_000m, wrong));
            await seed.Rules().EnsureMotherAsync(remittance);
            Assert.Equal([lines[2]], Origins(remittance));
        }
    }

    /// <summary>
    /// As linhas da mesma remessa se espalham pelas da mãe (100 t e 50 t): cada uma desconta o que as outras já tomaram,
    /// primeiro as de ponteiro válido, depois as já escolhidas, na ordem das linhas. Uma linha não se divide: 60 t + 60 t não
    /// cabem em 100 t + 50 t sem sobra, e a segunda vai à linha com mais saldo (50 t contra 40 t).
    /// </summary>
    [Fact]
    public async Task Lines_of_the_same_remittance_spread_over_the_lines_of_the_mother()
    {
        var seed = await Seed.CreateAsync();
        var (mother, lines) = await MotherWithLinesAsync(seed, (Seed.Product, 100_000m), (Seed.Product, 50_000m));

        var both = RemittanceOf(mother.Key, (60_000m, null), (60_000m, null));
        await seed.Rules().EnsureMotherAsync(both);
        Assert.Equal([lines[0], lines[1]], Origins(both));

        var whole = RemittanceOf(mother.Key, (100_000m, null), (50_000m, null));
        await seed.Rules().EnsureMotherAsync(whole);
        Assert.Equal([lines[0], lines[1]], Origins(whole));

        // O ponteiro válido conta primeiro, mesmo numa linha posterior.
        var pinned = RemittanceOf(mother.Key, (10_000m, null), (60_000m, lines[0]));
        await seed.Rules().EnsureMotherAsync(pinned);
        Assert.Equal([lines[1], lines[0]], Origins(pinned));
    }

    /// <summary>A remessa já Confirmada não disputa o saldo com ela mesma: o que ela gravou sai da conta.</summary>
    [Fact]
    public async Task Confirmed_remittance_does_not_compete_with_its_own_consumption()
    {
        var seed = await Seed.CreateAsync();
        var (mother, lines) = await MotherWithLinesAsync(seed, (Seed.Product, 100_000m), (Seed.Product, 50_000m));
        var stored = await seed.AddAsync(Remittance, mother: mother.Key, change: i =>
        {
            i.Items.Single().Quantity = 60_000m;
            i.Items.Single().PurchaseInvoiceItemOriginKey = lines[0];
        });
        var again = await seed.LoadAsync(stored.Key);
        again.Items.Single().PurchaseInvoiceItemOriginKey = null;

        await seed.Rules().EnsureMotherAsync(again);

        Assert.Equal(lines[0], again.Items.Single().PurchaseInvoiceItemOriginKey);
    }

    // --- mãe com remessa viva ---

    [Fact]
    public async Task Live_remittances_block_the_mother_and_are_named()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var pending = await seed.AddRemittanceAsync(mother.Key);
        var confirmed = await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Confirmed);
        await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Cancelled);

        await RefusesAsync(
            $"Esta NF mãe tem remessas vinculadas (nº {pending.TaxDocumentNumber}, {confirmed.TaxDocumentNumber}). Cancele ou desvincule as remessas antes.",
            () => seed.Rules().EnsureNoLiveRemittancesAsync(mother.Key));
    }

    [Fact]
    public async Task The_refusal_names_at_most_five_remittances()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        var numbers = new List<string?>();
        for (var i = 0; i < 6; i++)
            numbers.Add((await seed.AddRemittanceAsync(mother.Key)).TaxDocumentNumber);

        await RefusesAsync(
            $"Esta NF mãe tem remessas vinculadas (nº {string.Join(", ", numbers.Take(5))}, …). Cancele ou desvincule as remessas antes.",
            () => seed.Rules().EnsureNoLiveRemittancesAsync(mother.Key));
    }

    [Fact]
    public async Task Cancelled_remittances_and_other_pointers_do_not_block_the_mother()
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync();
        await seed.AddRemittanceAsync(mother.Key, InvoiceStatus.Cancelled);
        await seed.AddRemittanceAsync((await seed.AddMotherAsync()).Key);
        await seed.AddAsync(None, mother: mother.Key, type: PurchaseInvoiceType.Return);

        await seed.Rules().EnsureNoLiveRemittancesAsync(mother.Key);
    }

    /// <summary>O InMemory esconde LINQ que não traduz: o filtro e o limite têm de ir para o SQL.</summary>
    [Fact]
    public void Live_remittances_query_translates_to_sql()
    {
        using var context = SqlServer();

        var sql = PurchaseFutureDeliveryRules.LiveRemittanceNumbers(context, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[FutureDeliveryRole]", sql);
        Assert.Contains("[PurchaseInvoiceOriginKey]", sql);
        Assert.Contains("[InvoiceStatus]", sql);
        Assert.Contains("TOP(", sql);
    }

    private static AppDbContext SqlServer() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

    [Fact]
    public void Stored_state_query_translates_to_sql()
    {
        using var context = SqlServer();

        var sql = PurchaseFutureDeliveryRules.StoredStates(context, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[FutureDeliveryRole]", sql);
        Assert.Contains("[PurchaseInvoiceOriginKey]", sql);
        Assert.Contains("[InvoiceType]", sql);
        Assert.Contains("[Key] = @", sql);
        Assert.DoesNotContain("[CardCode]", sql);
    }

    [Fact]
    public void Live_coverage_links_query_translates_to_sql()
    {
        using var context = SqlServer();

        var where = Where(PurchaseFutureDeliveryRules.LiveCoverageLinks(context, Guid.NewGuid()).ToQueryString());

        Assert.Contains("[Side] = 1", where);
        Assert.Contains("[Status] <> 2", where);
        Assert.Contains("[PurchaseInvoiceKey] = @", where);
        Assert.DoesNotContain("[Kind]", where);
    }

    [Fact]
    public void Unconverted_reconciliations_query_translates_to_sql()
    {
        using var context = SqlServer();

        var sql = PurchaseFutureDeliveryRules.UnconvertedReconciliations(context, Guid.NewGuid()).ToQueryString();

        foreach (var part in new[] { "PURCHASE_FISCAL_RECONCILIATIONS", "[ConvertedAt] IS NULL", "FISCAL_COVERAGE_LINKS",
                     "PURCHASE_COVERAGE_PLANS", "[PurchaseInvoiceKey] = @" })
            Assert.Contains(part, sql);
    }

    [Fact]
    public void Return_origin_query_translates_to_sql()
    {
        using var context = SqlServer();

        var where = Where(PurchaseFutureDeliveryRules.OriginsWithRole(context, Guid.NewGuid()).ToQueryString());

        Assert.Contains("[Key] = @", where);
        Assert.Contains("[FutureDeliveryRole] <> ", where);
    }

    [Fact]
    public void Mother_header_and_lines_queries_translate_to_sql()
    {
        using var context = SqlServer();

        var header = PurchaseFutureDeliveryRules.ConfirmedMothers(context, Guid.NewGuid()).ToQueryString();
        var lines = PurchaseFutureDeliveryRules.MotherLines(context, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[Key] = @", Where(header));
        Assert.Contains("[FutureDeliveryRole] = ", Where(header));
        Assert.Contains("[InvoiceStatus] = ", Where(header));
        Assert.Contains("[CardCode]", header);
        Assert.Contains("[TaxDocumentNumber]", header);
        Assert.Contains("PURCHASE_INVOICES_ITEMS", lines, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[PurchaseInvoiceKey] = @", Where(lines));
    }

    /// <summary>Só o filtro: as colunas do documento inteiro também aparecem na projeção.</summary>
    private static string Where(string sql) => sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];

    // --- desligado ---

    [Theory]
    [InlineData("STANDALONE")]
    [InlineData("SAPB1")]
    public async Task Without_the_feature_nothing_is_validated(string erp)
    {
        var seed = await Seed.CreateAsync();
        var mother = await seed.AddMotherAsync(InvoiceStatus.Cancelled, Seed.OtherSupplier);
        await seed.AddRemittanceAsync(mother.Key);
        if (erp == "SAPB1")
            await seed.TurnOffAsync();
        seed.Erp = erp;
        seed.Producer = true;
        var remittance = Seed.Body(Remittance, mother.Key, PurchaseInvoiceType.Return, items: ["MILHO"]);

        await seed.Rules().EnsureRoleAllowedAsync(remittance);
        await seed.Rules().EnsureMotherAsync(remittance);
        await seed.Rules().EnsureNoLiveRemittancesAsync(mother.Key);

        Assert.Null(remittance.Items.Single().PurchaseInvoiceItemOriginKey);
    }
}
