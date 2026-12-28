using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1 (Tarefa 15): a leitura da cobertura de compra — Documento de Entrada, contratos e entregas oferecidos e a visão
/// do contrato (§12) — sobre o cenário do <see cref="PurchaseCoverageSeed"/>.
/// </summary>
public class PurchaseCoverageSummaryServiceTests
{
    /// <summary>Regra do produtor sem SAP: decide pelo valor dado.</summary>
    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private static PurchaseCoverageSummaryService Service(PurchaseCoverageSeed seed, string erp = "SAPB1", bool? producer = null) =>
        new(seed.FreshContext(), TestConfiguration.Erp(erp),
            new PurchaseCoverageCarrierResolver(seed.Db, producer is { } stays ? new FakeRuralProducerRule(stays) : null));

    /// <summary>"número-série" da NF, como a tela mostra.</summary>
    private static string TaxDocument(PurchaseInvoice invoice) => $"{invoice.TaxDocumentNumber}-{invoice.TaxDocumentSeries}";

    private static async Task SettingsAsync(PurchaseCoverageSeed seed, Action<SapIntegrationSettings> change)
    {
        await using var db = seed.FreshContext();
        change(await db.SapIntegrationSettings.SingleAsync());
        await db.SaveChangesAsync();
    }

    private static async Task ContractAsync(PurchaseCoverageSeed seed, PurchaseContract contract, Action<PurchaseContract> change)
    {
        await using var db = seed.FreshContext();
        change(await db.PurchaseContracts.SingleAsync(c => c.Key == contract.Key));
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- opções (a chave de compra)

    private static FiscalCoverageSummaryService Coverage(PurchaseCoverageSeed seed, string erp, IUserPermissions? permissions = null) =>
        new(seed.FreshContext(), new SalesContractsFixedVolumeService(seed.FreshContext()), TestConfiguration.Erp(erp),
            permissions ?? new FakeUserPermissions());

    /// <summary>Só o papel ADMIN, e conta as consultas de permissão feitas.</summary>
    private sealed class CountingAdminRole : IUserPermissions
    {
        public int Lookups { get; private set; }
        public Task<bool> HasAsync(string username, string permissionCode) { Lookups++; return Task.FromResult(false); }
        public Task<List<string>> GetAsync(string username) { Lookups++; return Task.FromResult(new List<string>()); }
        public Task<bool> HasRoleAsync(string username, string roleCode) { Lookups++; return Task.FromResult(roleCode == SiagroB1.Domain.Constants.Roles.Admin); }
    }

    [Fact]
    public async Task Options_can_manage_with_only_the_purchase_side_on_follows_the_coverage_permission()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync(); // venda sem data de início, compra ligada

        var granted = new FakeUserPermissions(PermissionCodes.FiscalCoverageManage);
        var withPermission = await Coverage(seed, "SAPB1", granted).OptionsAsync("ana");
        Assert.True(withPermission.CanManage);
        Assert.True(withPermission.PurchaseEnabled);
        // O resto do lado da venda segue no padrão.
        Assert.Equal((false, false, (DateTime?)null, false, false), (withPermission.Enabled, withPermission.AdvanceBillingEnabled,
            withPermission.StartDate, withPermission.AdjustmentsEnabled, withPermission.CanManageAdjustments));

        Assert.False((await Coverage(seed, "SAPB1").OptionsAsync("ana")).CanManage);
        Assert.True((await Coverage(seed, "SAPB1", new CountingAdminRole()).OptionsAsync("ana")).CanManage);
    }

    [Fact]
    public async Task Options_with_both_sides_off_do_not_look_up_permissions()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await SettingsAsync(seed, s => s.PurchaseCoverageEnabled = false);
        var counter = new CountingAdminRole();

        var options = await Coverage(seed, "SAPB1", counter).OptionsAsync("ana");
        var standalone = await Coverage(seed, "STANDALONE", counter).OptionsAsync("ana");

        Assert.False(options.CanManage || standalone.CanManage);
        Assert.Equal(0, counter.Lookups);
    }

    [Fact]
    public async Task Options_expose_the_purchase_flag_only_with_the_switch_on_in_SAPB1()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        // Com a cobertura de venda completa (com data de início) o flag da compra segue só a chave da compra.
        await SettingsAsync(seed, s => s.FiscalCoverageStartDate = PurchaseCoverageSeed.StartDate);

        Assert.True((await Coverage(seed, "SAPB1").OptionsAsync("ana")).PurchaseEnabled);

        // STANDALONE não consulta nem a configuração: tudo desligado.
        var standalone = await Coverage(seed, "STANDALONE").OptionsAsync("ana");
        Assert.False(standalone.PurchaseEnabled);
        Assert.False(standalone.Enabled);

        await SettingsAsync(seed, s => s.PurchaseCoverageEnabled = false);
        var off = await Coverage(seed, "SAPB1").OptionsAsync("ana");
        Assert.False(off.PurchaseEnabled);
        Assert.True(off.Enabled); // a cobertura de venda segue ligada
    }

    [Fact]
    public async Task Options_purchase_flag_does_not_depend_on_the_sales_start_date()
    {
        // Venda ligada sem data de início + compra ligada com a dela: o serviço de vínculo aceita, então o flag tem de ser true.
        var seed = await PurchaseCoverageSeed.CreateAsync();

        var options = await Coverage(seed, "SAPB1").OptionsAsync("ana");

        Assert.True(options.PurchaseEnabled);
        // O lado da venda segue como sempre: sem data de início a venda não está habilitada.
        Assert.Equal((false, false, (DateTime?)null, false, false, false),
            (options.Enabled, options.AdvanceBillingEnabled, options.StartDate, options.CanManage, options.AdjustmentsEnabled, options.CanManageAdjustments));
    }

    // ---------------------------------------------------------------- Documento de Entrada

    [Fact]
    public async Task Third_party_invoice_carries_itself_with_the_line_balance()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m, status: FiscalCoverageStatus.Pending);
        var reversed = await seed.AddLinkAsync(line, seed.Contract1, 3_000m, 6_000m, status: FiscalCoverageStatus.Reversed);

        var summary = await Service(seed).ForInvoiceAsync(invoice.Key);

        Assert.True(summary.Enabled);
        Assert.Equal("Self", summary.Carrier);
        Assert.Null(summary.Refusal);
        Assert.Null(summary.CounterNoteKey);
        var row = Assert.Single(summary.Lines);
        Assert.Equal((line.Key!.Value, "SOJA EM GRAOS", "KG", 30_000m, 60_000m), (row.PurchaseInvoiceItemKey, row.ItemName, row.UnitOfMeasureCode, row.QuantityKg, row.Amount));
        // Vivos (ativo + pendente) contam; o estornado não.
        Assert.Equal((15_000m, 30_000m, 15_000m, 30_000m), (row.LinkedQuantity, row.LinkedAmount, row.AvailableQuantity, row.AvailableAmount));
        // O histórico mostra o estornado também.
        Assert.Equal(3, summary.Links.Count);
        var active = summary.Links.Single(l => l.StorageTransactionKey == tx.Key);
        Assert.Equal((invoice.Key, invoice.InvoiceNumber, TaxDocument(invoice), "Normal", seed.Contract1.Code, tx.Code, FiscalCoverageStatus.Active),
            (active.PurchaseInvoiceKey, active.InvoiceNumber, active.TaxDocument, active.InvoiceType,
                active.ContractCode, active.StorageTransactionCode, active.Status));
        Assert.Contains(summary.Links, l => l.Key == reversed.Key && l.Status == FiscalCoverageStatus.Reversed);
        Assert.Empty(summary.Plans);
    }

    [Fact]
    public async Task Plans_count_in_the_line_balance_and_are_listed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddProducerInvoiceAsync();
        var plan = await seed.AddPlanAsync(line, seed.Contract1, 12_000m, 24_000m);

        var summary = await Service(seed, producer: true).ForInvoiceAsync(invoice.Key);

        Assert.Equal(("Plan", true, null), (summary.Carrier, summary.Enabled, summary.Refusal));
        var row = Assert.Single(summary.Lines);
        Assert.Equal((12_000m, 24_000m, 18_000m, 36_000m), (row.LinkedQuantity, row.LinkedAmount, row.AvailableQuantity, row.AvailableAmount));
        var listed = Assert.Single(summary.Plans);
        Assert.Equal((plan.Key, line.Key!.Value, seed.Contract1.Key, "PC-1", 12_000m, 24_000m),
            (listed.Key, listed.PurchaseInvoiceItemKey, listed.PurchaseContractKey, listed.ContractCode, listed.Quantity, listed.Amount));
    }

    [Fact]
    public async Task Producer_invoice_with_counter_note_points_to_it_and_shows_the_counter_note_read_only()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (note, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        await seed.AddLinkAsync(noteLine, seed.Contract1, 30_000m, 60_000m);

        var summary = await Service(seed, producer: true).ForInvoiceAsync(producer.Key);

        Assert.Equal(("CounterNote", note.Key, note.InvoiceNumber), (summary.Carrier, summary.CounterNoteKey, summary.CounterNoteNumber));
        Assert.Null(summary.Refusal);
        Assert.Empty(summary.Plans);
        // Quem carrega é a contranota: as linhas e os vínculos são os dela.
        Assert.Equal(noteLine.Key!.Value, Assert.Single(summary.Lines).PurchaseInvoiceItemKey);
        var link = Assert.Single(summary.Links);
        Assert.Equal((note.Key, note.InvoiceNumber), (link.PurchaseInvoiceKey, link.InvoiceNumber));
    }

    [Fact]
    public async Task Switch_off_answers_disabled_without_reading_the_document()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m);

        async Task AssertOff(PurchaseCoverageSummaryService service)
        {
            var summary = await service.ForInvoiceAsync(invoice.Key);
            Assert.False(summary.Enabled);
            Assert.Equal("None", summary.Carrier);
            Assert.Null(summary.Refusal);
            Assert.Empty(summary.Lines);
            Assert.Empty(summary.Links);
            Assert.Empty(summary.Plans);
            // Nem a existência do documento é lida com a chave desligada.
            Assert.False((await service.ForInvoiceAsync(Guid.NewGuid())).Enabled);
        }

        await AssertOff(Service(seed, erp: "STANDALONE"));
        await SettingsAsync(seed, s => s.PurchaseCoverageEnabled = false);
        await AssertOff(Service(seed));
    }

    [Fact]
    public async Task Document_that_cannot_carry_coverage_answers_the_refusal_not_an_error()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (cancelled, _) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Cancelled);
        var (complement, _) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.ValueComplement);

        var summary = await Service(seed).ForInvoiceAsync(cancelled.Key);

        Assert.True(summary.Enabled);
        Assert.Equal("None", summary.Carrier);
        Assert.Contains("está cancelado", summary.Refusal);
        Assert.Empty(summary.Lines);
        Assert.Empty(summary.Links);
        Assert.Contains("complemento de valor", (await Service(seed).ForInvoiceAsync(complement.Key)).Refusal);
    }

    [Fact]
    public async Task Unknown_document_line_or_contract_is_not_found()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var service = Service(seed);

        await Assert.ThrowsAsync<NotFoundException>(() => service.ForInvoiceAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<NotFoundException>(() => service.LinkableContractsAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<NotFoundException>(() => service.LinkableDeliveriesAsync(Guid.NewGuid(), seed.Contract1.Key));
        await Assert.ThrowsAsync<NotFoundException>(() => service.ForContractAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Line_without_kg_factor_has_no_kg_and_nothing_available()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(unit: "SC");

        var row = Assert.Single((await Service(seed).ForInvoiceAsync(invoice.Key)).Lines);

        // Sem fator não há como vincular: nada disponível.
        Assert.Equal((null, 0m, 0m), (row.QuantityKg, row.AvailableQuantity, row.AvailableAmount));
    }

    [Fact]
    public async Task Firm_document_code_is_the_one_generated_for_the_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var withFirm = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var withoutFirm = await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m);
        seed.Db.Context.FinancialDocuments.AddRange(
            Firm("FD-OPEN", withFirm.Key, FinancialDocumentStatus.Open),
            Firm("FD-CANCELED", withoutFirm.Key, FinancialDocumentStatus.Canceled));
        await seed.Db.SaveChangesAsync();

        var summary = await Service(seed).ForInvoiceAsync(invoice.Key);

        Assert.Equal("FD-OPEN", summary.Links.Single(l => l.Key == withFirm.Key).FirmDocumentCode);
        Assert.Null(summary.Links.Single(l => l.Key == withoutFirm.Key).FirmDocumentCode);
    }

    private static FinancialDocument Firm(string code, Guid linkKey, FinancialDocumentStatus status) => new()
    {
        Key = Guid.NewGuid(), Code = code, DocNumberKey = Guid.NewGuid(), BranchCode = "01", Direction = FinancialDirection.Payable,
        Nature = FinancialDocumentNature.Firm, Status = status, CardCode = PurchaseCoverageSeed.Supplier, CardName = "Fornecedor",
        DocumentDate = DateTime.Today, DueDate = DateTime.Today, Currency = CurrencyType.Brl, NetAmount = 1m,
        OriginType = FinancialDocumentOrigin.PurchaseFiscalReconciliation, OriginKey = linkKey,
    };

    // ---------------------------------------------------------------- contratos oferecidos

    [Fact]
    public async Task Linkable_contracts_are_approved_of_the_same_supplier_and_item()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        await using (var db = seed.FreshContext())
        {
            // Outro cadastro do mesmo CPF (produtor com 2 inscrições): o contrato dele também é oferecido.
            db.BusinessPartners.Add(new BusinessPartner { CardCode = "F0002", CardName = "Mesma pessoa", TaxId = "123.456.789-01", CardType = "S" });
            db.PurchaseContracts.AddRange(
                Contract("OUTRO-FORN", cardCode: "F9999"),
                Contract("OUTRO-PROD", itemCode: "OUTRO"),
                Contract("RASCUNHO", status: ContractStatus.Draft),
                Contract("MESMO-DONO", cardCode: "F0002"));
            await db.SaveChangesAsync();
        }

        var offered = await Service(seed).LinkableContractsAsync(line.Key!.Value);

        Assert.Equal(["MESMO-DONO", "PC-1", "PC-2"], offered.Select(c => c.Code).Order());
        Assert.All(offered, c => Assert.Equal((PurchaseCoverageSeed.Product, false), (c.ItemCode, c.IsLineContract)));

        // O contrato da linha aparece marcado e na frente.
        await using (var db = seed.FreshContext())
        {
            (await db.PurchaseInvoicesItems.SingleAsync(i => i.Key == line.Key)).PurchaseContractKey = seed.Contract2.Key;
            await db.SaveChangesAsync();
        }

        var marked = await Service(seed).LinkableContractsAsync(line.Key!.Value);
        Assert.Equal(("PC-2", true), (marked[0].Code, marked[0].IsLineContract));
        Assert.False(marked[1].IsLineContract);
        Assert.Equal(seed.Contract2.Key, marked[0].PurchaseContractKey);
    }

    private static PurchaseContract Contract(string code, string cardCode = PurchaseCoverageSeed.Supplier,
        string itemCode = PurchaseCoverageSeed.Product, ContractStatus status = ContractStatus.Approved) => new()
    {
        Key = Guid.NewGuid(), Code = code, CardCode = cardCode, ItemCode = itemCode, UnitOfMeasureCode = "KG",
        HarvestSeasonCode = "25/26", Status = status, TotalVolume = 1_000m, FreightTerms = FreightTerms.Cif, DeliveryLocationCode = "01",
    };

    [Fact]
    public async Task Linkable_contracts_of_another_product_are_offered_when_the_setting_does_not_require_the_same_item()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync(requireSameItem: false);
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        await using (var db = seed.FreshContext())
        {
            db.PurchaseContracts.Add(Contract("OUTRO-PROD", itemCode: "OUTRO"));
            await db.SaveChangesAsync();
        }

        Assert.Contains("OUTRO-PROD", (await Service(seed).LinkableContractsAsync(line.Key!.Value)).Select(c => c.Code));
    }

    [Fact]
    public async Task Linkable_contracts_are_empty_with_the_switch_off_or_when_the_document_cannot_carry()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var (_, cancelledLine) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Cancelled);
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        await seed.AddCounterNoteAsync(producer, producerLine);

        Assert.Empty(await Service(seed).LinkableContractsAsync(cancelledLine.Key!.Value));
        // A NF do produtor com contranota não recebe vínculo: quem carrega é a contranota.
        Assert.Empty(await Service(seed, producer: true).LinkableContractsAsync(producerLine.Key!.Value));
        Assert.NotEmpty(await Service(seed).LinkableContractsAsync(line.Key!.Value));

        await SettingsAsync(seed, s => s.PurchaseCoverageEnabled = false);
        Assert.Empty(await Service(seed).LinkableContractsAsync(line.Key!.Value));
        Assert.Empty(await Service(seed, erp: "STANDALONE").LinkableContractsAsync(line.Key!.Value));
    }

    // ---------------------------------------------------------------- entregas oferecidas

    [Fact]
    public async Task Linkable_deliveries_are_allocated_in_the_contract_with_the_invoice_sense_and_product()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var good = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var gain = await seed.AddTransactionAsync(seed.Contract1, 500m, StorageTransactionType.PurchaseDischargeGain);
        await seed.AddTransactionAsync(seed.Contract2, 7_000m);                                        // outro contrato
        await seed.AddTransactionAsync(null, 7_000m);                                                  // sem alocação
        await seed.AddTransactionAsync(seed.Contract1, 4_000m, StorageTransactionType.PurchaseReturn); // sentido oposto
        await seed.AddTransactionAsync(seed.Contract1, 4_000m, StorageTransactionType.Transfer);       // tipo que não concilia
        var cancelled = await seed.AddTransactionAsync(seed.Contract1, 3_000m);
        await using (var db = seed.FreshContext())
        {
            (await db.StorageTransactions.SingleAsync(t => t.Key == cancelled.Key)).TransactionStatus = StorageTransactionsStatus.Cancelled;
            await db.SaveChangesAsync();
        }

        var offered = await Service(seed).LinkableDeliveriesAsync(line.Key!.Value, seed.Contract1.Key);

        Assert.Equal(new[] { good.Key, gain.Key }.Order(), offered.Select(d => d.StorageTransactionKey).Order());
        var row = offered.Single(d => d.StorageTransactionKey == good.Key);
        Assert.Equal((good.Code, "Compra", 10_000m, 0m, 0m, 10_000m, ""),
            (row.Code, row.TypeName, row.AllocatedQuantity, row.CoveredQuantity, row.PendingQuantity, row.BalanceQuantity, row.InvoiceNumbers));
        Assert.Equal(new DateTime(2026, 10, 10), row.Date);
    }

    [Fact]
    public async Task Linkable_deliveries_for_a_return_invoice_are_the_return_sense_and_ignore_other_products()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.Return);
        var back = await seed.AddTransactionAsync(seed.Contract1, 4_000m, StorageTransactionType.PurchaseReturn);
        var loss = await seed.AddTransactionAsync(seed.Contract1, 100m, StorageTransactionType.PurchaseDischargeLoss);
        await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var otherItem = await seed.AddTransactionAsync(seed.Contract1, 2_000m, StorageTransactionType.PurchaseReturn);
        var changeReturn = await seed.AddTransactionAsync(seed.Contract1, 1_000m, StorageTransactionType.PurchaseReturn);
        await using (var db = seed.FreshContext())
        {
            (await db.StorageTransactions.SingleAsync(t => t.Key == otherItem.Key)).ItemCode = "OUTRO";
            (await db.StorageTransactions.SingleAsync(t => t.Key == changeReturn.Key)).PurchaseTransactionChangeKey = Guid.NewGuid();
            await db.SaveChangesAsync();
        }

        var offered = await Service(seed).LinkableDeliveriesAsync(line.Key!.Value, seed.Contract1.Key);

        Assert.Equal(new[] { back.Key, loss.Key }.Order(), offered.Select(d => d.StorageTransactionKey).Order());
    }

    [Fact]
    public async Task Linkable_deliveries_are_empty_when_the_contract_would_be_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await ContractAsync(seed, seed.Contract1, c => c.Status = ContractStatus.Draft);

        Assert.Empty(await Service(seed).LinkableDeliveriesAsync(line.Key!.Value, seed.Contract1.Key));
        Assert.Empty(await Service(seed).LinkableDeliveriesAsync(line.Key!.Value, Guid.NewGuid()));
    }

    // ---------------------------------------------------------------- visão do contrato (§12)

    [Fact]
    public async Task Contract_view_with_price_gives_the_balance_in_kg_and_reais()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await ContractAsync(seed, seed.Contract1, c => { c.StandardPrice = 2m; c.StandardCurrency = CurrencyType.Brl; });
        var (note, line) = await seed.AddThirdPartyInvoiceAsync(40_000m);
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 30_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m, delivery);                                  // ativo
        await seed.AddLinkAsync(line, seed.Contract1, 5_000m, 10_000m, delivery, FiscalCoverageStatus.Pending);     // pendente
        await seed.AddLinkAsync(line, seed.Contract1, 2_000m, 4_000m, delivery, FiscalCoverageStatus.Reversed);     // estornado: fora
        await seed.AddLinkAsync(line, seed.Contract2, 9_000m, 18_000m);                                              // outro contrato

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((seed.Contract1.Key, 1_000_000m, 30_000m), (view.PurchaseContractKey, view.ContractedQuantity, view.DeliveredQuantity));
        Assert.Equal((20_000m, 5_000m, 10_000m, 0m), (view.CoveredQuantity, view.PendingQuantity, view.BalanceQuantity, view.ContractOnlyQuantity));
        Assert.Equal((2m, 60_000m, 40_000m, 10_000m, 20_000m),
            (view.PricePerKg, view.DeliveredAmount, view.CoveredAmount, view.PendingAmount, view.BalanceAmount));
        var row = Assert.Single(view.Deliveries);
        Assert.Equal((delivery.Key, 30_000m, 20_000m, 5_000m, 10_000m, TaxDocument(note)),
            (row.StorageTransactionKey, row.AllocatedQuantity, row.CoveredQuantity, row.PendingQuantity, row.BalanceQuantity, row.InvoiceNumbers));
        // O histórico do contrato traz também o estornado.
        Assert.Equal(3, view.Links.Count);
        Assert.Contains(view.Links, l => l.Status == FiscalCoverageStatus.Reversed);
        Assert.All(view.Links, l => Assert.Equal(note.Key, l.PurchaseInvoiceKey));
    }

    [Theory]
    [InlineData(CurrencyType.Usd, 2.0, "KG")]
    [InlineData(CurrencyType.Brl, 0.0, "KG")]
    [InlineData(CurrencyType.Brl, 2.0, "SC")] // unidade sem fator
    public async Task Contract_view_without_a_reais_price_per_kg_gives_kg_only(CurrencyType currency, double price, string unit)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await ContractAsync(seed, seed.Contract1, c => { c.StandardPrice = (decimal)price; c.StandardCurrency = currency; c.UnitOfMeasureCode = unit; });
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 30_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m, delivery);

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((null, null, null), (view.PricePerKg, view.DeliveredAmount, view.BalanceAmount));
        Assert.Equal((20_000m, 40_000m), (view.CoveredQuantity, view.CoveredAmount));
        Assert.Equal(10_000m, view.BalanceQuantity);
    }

    [Fact]
    public async Task Contract_in_a_commercial_unit_is_shown_in_kg_with_the_price_per_kg()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        // Saca de 60 kg a R$ 120,00 = R$ 2,00 por kg; 500 sacas entregues = 30.000 kg.
        await using (var db = seed.FreshContext())
        {
            db.ItemComplements.Add(new ItemComplement
                { ItemCode = PurchaseCoverageSeed.Product, CommercialUnitOfMeasureCode = "SC", CommercialFactor = 60m });
            await db.SaveChangesAsync();
        }

        await ContractAsync(seed, seed.Contract1, c =>
        {
            c.UnitOfMeasureCode = "SC"; c.StandardPrice = 120m; c.TotalVolume = 1_000m; c.StandardCurrency = CurrencyType.Brl;
        });
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 500m);

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((60_000m, 30_000m, 2m, 60_000m), (view.ContractedQuantity, view.DeliveredQuantity, view.PricePerKg, view.DeliveredAmount));
        Assert.Equal(30_000m, Assert.Single(view.Deliveries).AllocatedQuantity);
        Assert.Equal(delivery.Key, view.Deliveries[0].StorageTransactionKey);
    }

    [Fact]
    public async Task Contract_view_signs_return_invoices_negative_and_follows_the_allocation_sign()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, normal) = await seed.AddThirdPartyInvoiceAsync(30_000m);
        var (returnNote, returned) = await seed.AddThirdPartyInvoiceAsync(4_000m, type: PurchaseInvoiceType.Return);
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 30_000m);
        var back = await seed.AddTransactionAsync(seed.Contract1, 4_000m, StorageTransactionType.PurchaseReturn);
        await using (var db = seed.FreshContext())
        {
            (await db.PurchaseContractsAllocations.SingleAsync(a => a.StorageTransactionKey == back.Key)).Volume = -4_000m;
            await db.SaveChangesAsync();
        }

        await seed.AddLinkAsync(normal, seed.Contract1, 30_000m, 60_000m, delivery);
        await seed.AddLinkAsync(returned, seed.Contract1, 4_000m, 8_000m, back);
        await seed.AddLinkAsync(returned, seed.Contract1, 500m, 1_000m, status: FiscalCoverageStatus.Pending);

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        // Entregue com o sinal da alocação; coberto e pendente negativos quando a NF é de devolução.
        Assert.Equal((26_000m, 26_000m, -500m, -500m), (view.DeliveredQuantity, view.CoveredQuantity, view.PendingQuantity, view.ContractOnlyQuantity));
        Assert.Equal((0m, 52_000m, -1_000m), (view.BalanceQuantity, view.CoveredAmount, view.PendingAmount));
        var backRow = view.Deliveries.Single(d => d.StorageTransactionKey == back.Key);
        Assert.Equal((-4_000m, -4_000m, 0m), (backRow.AllocatedQuantity, backRow.CoveredQuantity, backRow.BalanceQuantity));
        Assert.Equal(returnNote.Key, view.Links.Single(l => l.Quantity == 500m).PurchaseInvoiceKey);
    }

    [Fact]
    public async Task Contract_only_links_count_as_covered_and_are_reported_apart()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 30_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m, delivery);
        await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m);

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((21_000m, 9_000m, 1_000m), (view.CoveredQuantity, view.BalanceQuantity, view.ContractOnlyQuantity));
        // A entrega só conta o que cobre ela.
        Assert.Equal((20_000m, 10_000m), (view.Deliveries.Single().CoveredQuantity, view.Deliveries.Single().BalanceQuantity));
    }

    [Fact]
    public async Task Contract_view_lists_the_invoices_of_a_delivery_without_repeating_them()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (firstNote, first) = await seed.AddThirdPartyInvoiceAsync(20_000m);
        var (secondNote, second) = await seed.AddThirdPartyInvoiceAsync(20_000m);
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 30_000m);
        await seed.AddLinkAsync(first, seed.Contract1, 10_000m, 20_000m, delivery);
        await seed.AddLinkAsync(first, seed.Contract1, 5_000m, 10_000m, delivery);
        await seed.AddLinkAsync(second, seed.Contract1, 5_000m, 10_000m, delivery);

        var row = Assert.Single((await Service(seed).ForContractAsync(seed.Contract1.Key)).Deliveries);

        Assert.Equal($"{TaxDocument(firstNote)}, {TaxDocument(secondNote)}", row.InvoiceNumbers);
    }

    [Fact]
    public async Task Contract_view_is_zeroed_with_the_switch_off()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await seed.AddThirdPartyInvoiceAsync();
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 30_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m, delivery);

        async Task AssertZeroed(PurchaseCoverageSummaryService service)
        {
            var view = await service.ForContractAsync(seed.Contract1.Key);
            Assert.Equal(seed.Contract1.Key, view.PurchaseContractKey);
            Assert.Equal(0m, view.ContractedQuantity + view.DeliveredQuantity + view.CoveredQuantity + view.PendingQuantity
                             + view.BalanceQuantity + view.ContractOnlyQuantity + view.CoveredAmount + view.PendingAmount);
            Assert.Equal((null, null, null), (view.PricePerKg, view.DeliveredAmount, view.BalanceAmount));
            Assert.Empty(view.Deliveries);
            Assert.Empty(view.Links);
        }

        await AssertZeroed(Service(seed, erp: "STANDALONE"));
        await SettingsAsync(seed, s => s.PurchaseCoverageEnabled = false);
        await AssertZeroed(Service(seed));
        // Existir ou não, com a chave desligada, não se lê: o contrato desconhecido também volta zerado.
        Assert.Empty((await Service(seed).ForContractAsync(Guid.NewGuid())).Deliveries);
    }

    // ---------------------------------------------------------------- NF mãe de entrega futura (GAC-1226 parte B, spec §7.3)

    /// <summary>
    /// Contrato com 80 t entregues: remessas cobrem 50 t da entrega, 6 t só do contrato e 4 t pendentes. Com
    /// <paramref name="withMother"/>, a NF mãe de 100 t (e outra pendente, de 10 t) cobre o contrato.
    /// </summary>
    private static async Task<(PurchaseCoverageSeed Seed, PurchaseInvoice? Mother, StorageTransaction Delivery)> FutureDeliveryAsync(bool withMother)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await ContractAsync(seed, seed.Contract1, c => { c.StandardPrice = 2m; c.StandardCurrency = CurrencyType.Brl; });
        PurchaseInvoice? mother = null;
        PurchaseInvoiceItem line;
        if (withMother)
        {
            (mother, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
            await seed.AddLinkedMotherAsync(seed.Contract1, 10_000m, FiscalCoverageStatus.Pending);
            (_, line) = await seed.AddRemittanceAsync(mother, 60_000m);
        }
        else
            (_, line) = await seed.AddThirdPartyInvoiceAsync(60_000m);

        var delivery = await seed.AddTransactionAsync(seed.Contract1, 80_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 50_000m, 100_000m, delivery);
        await seed.AddLinkAsync(line, seed.Contract1, 6_000m, 12_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 4_000m, 8_000m, delivery, FiscalCoverageStatus.Pending);
        return (seed, mother, delivery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contract_view_sums_are_the_same_with_and_without_a_mother_invoice(bool withMother)
    {
        var (seed, _, _) = await FutureDeliveryAsync(withMother);

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((80_000m, 56_000m, 4_000m, 24_000m, 6_000m),
            (view.DeliveredQuantity, view.CoveredQuantity, view.PendingQuantity, view.BalanceQuantity, view.ContractOnlyQuantity));
        Assert.Equal((160_000m, 112_000m, 8_000m, 48_000m),
            (view.DeliveredAmount, view.CoveredAmount, view.PendingAmount, view.BalanceAmount));
        var row = Assert.Single(view.Deliveries);
        Assert.Equal((80_000m, 50_000m, 4_000m, 30_000m),
            (row.AllocatedQuantity, row.CoveredQuantity, row.PendingQuantity, row.BalanceQuantity));
    }

    [Fact]
    public async Task Mother_of_100_t_and_remittances_of_60_t_cover_60_t_of_the_contract()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        var (_, line) = await seed.AddRemittanceAsync(mother, 60_000m);
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 60_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 60_000m, 120_000m, delivery);

        var view = await Service(seed).ForContractAsync(seed.Contract1.Key);

        Assert.Equal((60_000m, 120_000m, 0m, 0m), (view.CoveredQuantity, view.CoveredAmount, view.BalanceQuantity, view.ContractOnlyQuantity));
    }

    [Fact]
    public async Task Contract_view_lists_the_mother_link_with_its_kind()
    {
        var (seed, mother, _) = await FutureDeliveryAsync(withMother: true);

        var links = (await Service(seed).ForContractAsync(seed.Contract1.Key)).Links;

        Assert.Equal(5, links.Count);
        Assert.Equal(FiscalCoverageKind.FutureDeliveryInvoice, Assert.Single(links, l => l.PurchaseInvoiceKey == mother!.Key).Kind);
        Assert.Equal(3, links.Count(l => l.Kind == FiscalCoverageKind.Invoice));
    }

    [Fact]
    public async Task Mother_document_shows_its_links_with_the_kind_and_they_consume_the_line()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, line, link) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);

        var dto = await Service(seed).ForInvoiceAsync(mother.Key);

        var row = Assert.Single(dto.Links);
        Assert.Equal((link.Key, FiscalCoverageKind.FutureDeliveryInvoice), (row.Key, row.Kind));
        // Teto da linha: conta todos os vínculos, de qualquer natureza.
        var lineDto = Assert.Single(dto.Lines);
        Assert.Equal((line.Key!.Value, 100_000m, 0m), (lineDto.PurchaseInvoiceItemKey, lineDto.LinkedQuantity, lineDto.AvailableQuantity));
    }

    /// <summary>
    /// A NF mãe não recebe vínculo com romaneio; a leitura não depende disso: se um existir, a entrega não o soma nem o cita.
    /// </summary>
    [Fact]
    public async Task Deliveries_ignore_a_mother_link_even_with_a_transaction()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 100_000m);
        var (remittance, line) = await seed.AddRemittanceAsync(mother, 60_000m);
        var delivery = await seed.AddTransactionAsync(seed.Contract1, 80_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 50_000m, 100_000m, delivery);
        await seed.AddLinkAsync(motherLine, seed.Contract1, 7_000m, 14_000m, delivery, kind: FiscalCoverageKind.FutureDeliveryInvoice);

        var ofContract = Assert.Single((await Service(seed).ForContractAsync(seed.Contract1.Key)).Deliveries);
        var linkable = Assert.Single(await Service(seed).LinkableDeliveriesAsync(line.Key!.Value, seed.Contract1.Key));

        foreach (var row in new[] { ofContract, linkable })
            Assert.Equal((50_000m, 30_000m, TaxDocument(remittance)), (row.CoveredQuantity, row.BalanceQuantity, row.InvoiceNumbers));
    }
}
