using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFiscalReconciliations;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Queries;
using static SiagroB1.Domain.Enums.PurchaseFutureDeliveryRole;

namespace SiagroB1.Application.Tests.Financials;

/// <summary>
/// Título firme na entrega futura da compra (GAC-1226 parte B, spec §9): o vínculo da NF mãe (só de contrato) gera o firme e
/// nenhum vínculo da remessa gera, por qualquer serviço que crie, ative ou estorne vínculo de compra.
/// </summary>
public class FinancialDocumentsFirmFutureDeliveryTests
{
    private const int UsageCode = 1;

    // ---------- montagem ----------

    /// <summary>30.000 kg a R$ 2,00, frete de R$ 300,00 e Funrural de R$ 900,00: o firme de 10.000 kg vale R$ 19.800,00.</summary>
    private const decimal FirmOfTenTons = 19_800m;

    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> InvoiceAsync(PurchaseCoverageSeed seed,
        PurchaseFutureDeliveryRole role, Guid? mother = null, InvoiceStatus status = InvoiceStatus.Confirmed)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: status);
        invoice.FutureDeliveryRole = role;
        invoice.PurchaseInvoiceOriginKey = mother;
        line.UsageCode = UsageCode;
        line.FreightValue = 300m;
        line.FunruralInssValue = 900m;
        await seed.Db.SaveChangesAsync();
        return (invoice, line);
    }

    private static async Task<Guid> CreateAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line, PurchaseContract contract,
        StorageTransaction? tx = null, decimal kg = 10_000m) =>
        await new PurchaseCoverageCreateLinkService(seed.Db.Context, TestConfiguration.Erp("SAPB1"), new FakeNfeNumberReservationService(),
                new PurchaseCoverageCarrierResolver(seed.Db), FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"))
            .ExecuteAsync(new PurchaseCoverageLinkRequest(line.Key!.Value, contract.Key, tx?.Key, kg, kg * 2m), "ana");

    private static Task<List<Guid>> DistributeAsync(PurchaseCoverageSeed seed, Guid linkKey, StorageTransaction tx, decimal kg) =>
        new PurchaseCoverageDistributeService(seed.Db.Context, TestConfiguration.Erp("SAPB1"), new FakeNfeNumberReservationService(),
                FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"))
            .ExecuteAsync(linkKey, [new PurchaseCoverageDistribution(tx.Key, kg)], "ana");

    private static Task ReconcileAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line, StorageTransaction tx, decimal kg) =>
        new PurchaseFiscalReconciliationService(seed.Db, FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"),
                TestConfiguration.Erp("SAPB1"), new FakeNfeNumberReservationService(), new PurchaseCoverageCarrierResolver(seed.Db))
            .SaveAsync([new FiscalReconciliationPairDto
            {
                PurchaseInvoiceItemKey = line.Key!.Value, StorageTransactionKey = tx.Key, Quantity = kg,
            }], "ana");

    private static Task ConfirmAsync(PurchaseCoverageSeed seed, PurchaseInvoice invoice) =>
        TaxTestServices.PurchaseConfirm(seed.Db, "SAPB1").ExecuteAsync(invoice.Key, "ana");

    private static async Task<int> ConvertAsync(PurchaseCoverageSeed seed)
    {
        seed.Db.Context.ChangeTracker.Clear();
        return await new PurchaseCoverageConversionService(seed.Db.Context, TestConfiguration.Erp("SAPB1"),
                new FakeNfeNumberReservationService { NonReentrant = true }, new PurchaseCoverageCarrierResolver(seed.Db),
                FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"), null)
            .ExecuteAsync();
    }

    private static List<FinancialDocument> Firms(PurchaseCoverageSeed seed)
    {
        using var fresh = seed.FreshContext();
        return fresh.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation).ToList();
    }

    private static List<FinancialDocument> ActiveFirms(PurchaseCoverageSeed seed) =>
        Firms(seed).Where(d => d.Status != FinancialDocumentStatus.Canceled).ToList();

    private static async Task<FiscalCoverageLink> ReadLinkAsync(PurchaseCoverageSeed seed, Guid key) =>
        (await seed.ReadLinksAsync()).Single(l => l.Key == key);

    private static void AssertMotherFirm(FinancialDocument firm, PurchaseInvoice mother, Guid linkKey, PurchaseContract contract,
        decimal amount = FirmOfTenTons)
    {
        Assert.Equal((FinancialDocumentOrigin.PurchaseFiscalReconciliation, (Guid?)linkKey), (firm.OriginType, firm.OriginKey));
        Assert.Equal((amount, FinancialDocumentNature.Firm, FinancialDocumentStatus.Open), (firm.NetAmount, firm.Nature, firm.Status));
        Assert.Equal((contract.Key, contract.Code), (firm.PurchaseContractKey!.Value, firm.OriginDocNumber));
        Assert.Equal((mother.Key, mother.CardCode), (firm.PurchaseInvoiceKey!.Value, firm.CardCode));
        Assert.Equal((null, null), (firm.StorageTransactionKey, firm.StorageTransactionCode));
        Assert.True(firm.IsPurchaseFirmPayable);
    }

    /// <summary>NF mãe confirmada com 10.000 kg vinculados ao PC-1 e o firme dela.</summary>
    private static async Task<(PurchaseInvoice Mother, PurchaseInvoiceItem Line, Guid LinkKey, FinancialDocument Firm)> MotherWithFirmAsync(
        PurchaseCoverageSeed seed)
    {
        var (mother, line) = await InvoiceAsync(seed, Mother);
        var key = await CreateAsync(seed, line, seed.Contract1);
        var firm = Assert.Single(ActiveFirms(seed));
        seed.Db.Context.ChangeTracker.Clear();
        return (mother, line, key, firm);
    }

    private static async Task ComposeAsync(PurchaseCoverageSeed seed, FinancialDocument firm)
    {
        var provisional = new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FN-PROV-1", CardCode = PurchaseCoverageSeed.Supplier,
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Provisional,
            Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31), NetAmount = 100_000m,
            OriginType = FinancialDocumentOrigin.PurchaseContractPriceFixation, OriginKey = Guid.NewGuid(),
            OriginDocNumber = seed.Contract1.Code, PurchaseContractKey = seed.Contract1.Key, BranchCode = "01",
            Currency = CurrencyType.Brl,
        };
        seed.Db.Context.FinancialDocuments.Add(provisional);
        seed.Db.Context.FinancialDocumentCompositions.Add(new FinancialDocumentComposition
            { Key = Guid.NewGuid(), ProvisionalDocumentKey = provisional.Key, ComposedDocumentKey = firm.Key, Amount = firm.NetAmount });
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
    }

    // ---------- a decisão ----------

    [Theory]
    [InlineData(None, FiscalCoverageKind.Invoice, true, true)]
    [InlineData(None, FiscalCoverageKind.Invoice, false, false)]
    [InlineData(Mother, FiscalCoverageKind.FutureDeliveryInvoice, false, true)]
    [InlineData(Mother, FiscalCoverageKind.Invoice, false, false)]
    [InlineData(Mother, FiscalCoverageKind.Invoice, true, false)]
    [InlineData(Remittance, FiscalCoverageKind.Invoice, true, false)]
    [InlineData(Remittance, FiscalCoverageKind.Invoice, false, false)]
    public void Role_kind_and_delivery_decide_and_only_the_active_link_generates(
        PurchaseFutureDeliveryRole role, FiscalCoverageKind kind, bool withDelivery, bool expected)
    {
        Assert.Equal(expected, PurchaseFirmPayableRules.LinkCarriesFirm(role, kind, withDelivery));
        Assert.Equal(expected, PurchaseFirmPayableRules.GeneratesFirm(FiscalCoverageStatus.Active, role, kind, withDelivery));
        Assert.False(PurchaseFirmPayableRules.GeneratesFirm(FiscalCoverageStatus.Pending, role, kind, withDelivery));
        Assert.False(PurchaseFirmPayableRules.GeneratesFirm(FiscalCoverageStatus.Reversed, role, kind, withDelivery));
    }

    /// <summary>Desligada a cobertura de compra, a entrega futura não existe: a conciliação antiga gera o firme de sempre.</summary>
    [Theory]
    [InlineData(Mother, false, 1)]
    [InlineData(Remittance, false, 1)]
    [InlineData(Mother, true, 0)]
    [InlineData(Remittance, true, 0)]
    public async Task Old_reconciliation_ignores_the_role_when_the_coverage_is_off(PurchaseFutureDeliveryRole role, bool coverageOn,
        int firms)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, role);
        line.PurchaseContractKey = seed.Contract1.Key;
        (await seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = coverageOn;
        var row = await seed.AddReconciliationAsync(line, await seed.AddTransactionAsync(seed.Contract1, 10_000m), 10_000m);

        await FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueSyncAsync(row, "ana");
        await seed.Db.SaveChangesAsync();

        var created = ActiveFirms(seed);
        Assert.Equal(firms, created.Count);
        Assert.All(created, f => Assert.Equal((FirmOfTenTons, (Guid?)row.Key), (f.NetAmount, f.OriginKey)));
    }

    // ---------- NF mãe: nasce ----------

    [Fact]
    public async Task Linking_a_confirmed_mother_creates_one_firm_per_contract_without_a_delivery()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, line) = await InvoiceAsync(seed, Mother);

        var first = await CreateAsync(seed, line, seed.Contract1);
        var second = await CreateAsync(seed, line, seed.Contract2, kg: 20_000m);

        var firms = ActiveFirms(seed);
        Assert.Equal(2, firms.Count);
        AssertMotherFirm(firms.Single(f => f.OriginKey == first), mother, first, seed.Contract1);
        AssertMotherFirm(firms.Single(f => f.OriginKey == second), mother, second, seed.Contract2, 39_600m);
    }

    [Fact]
    public async Task Pending_mother_creates_the_firm_only_when_confirmed()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, line) = await InvoiceAsync(seed, Mother, status: InvoiceStatus.Pending);
        var key = await CreateAsync(seed, line, seed.Contract1);
        Assert.Empty(Firms(seed));

        await ConfirmAsync(seed, mother);

        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, key)).Status);
        AssertMotherFirm(Assert.Single(Firms(seed)), mother, key, seed.Contract1);
    }

    // ---------- documento comum só de contrato: continua sem firme ----------

    [Theory]
    [InlineData("criar")]
    [InlineData("confirmar")]
    [InlineData("sobra da distribuição")]
    public async Task Ordinary_contract_only_link_still_creates_no_firm(string trigger)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await InvoiceAsync(seed, None, status: trigger == "confirmar" ? InvoiceStatus.Pending : InvoiceStatus.Confirmed);
        var key = await CreateAsync(seed, line, seed.Contract1);
        if (trigger == "confirmar")
            await ConfirmAsync(seed, invoice);
        if (trigger != "sobra da distribuição")
        {
            Assert.Empty(Firms(seed));
            return;
        }

        var tx = await seed.AddTransactionAsync(seed.Contract1, 6_000m);
        await DistributeAsync(seed, key, tx, 6_000m);

        // Só a parte com romaneio: 6.000 kg.
        var firm = Assert.Single(Firms(seed));
        Assert.Equal((11_880m, (Guid?)tx.Key, (Guid?)seed.Contract1.Key),
            (firm.NetAmount, firm.StorageTransactionKey, firm.PurchaseContractKey));
        Assert.Equal((await seed.ReadLinksAsync()).Single(l => l.StorageTransactionKey == tx.Key).Key, firm.OriginKey);
    }

    // ---------- remessa: nunca, por gatilho ----------

    [Theory]
    [InlineData("criar com romaneio")]
    [InlineData("criar só de contrato")]
    [InlineData("distribuir")]
    [InlineData("confirmar com romaneio")]
    [InlineData("confirmar só de contrato")]
    [InlineData("conciliar")]
    [InlineData("converter")]
    public async Task Remittance_never_creates_a_firm(string trigger)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, motherLink, motherFirm) = await MotherWithFirmAsync(seed);
        var pending = trigger.StartsWith("confirmar", StringComparison.Ordinal);
        var (remittance, line) = await InvoiceAsync(seed, Remittance, mother.Key, pending ? InvoiceStatus.Pending : InvoiceStatus.Confirmed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        switch (trigger)
        {
            case "criar com romaneio": await CreateAsync(seed, line, seed.Contract1, tx); break;
            case "criar só de contrato": await CreateAsync(seed, line, seed.Contract1); break;
            case "distribuir": await DistributeAsync(seed, await CreateAsync(seed, line, seed.Contract1), tx, 6_000m); break;
            case "confirmar com romaneio":
                await CreateAsync(seed, line, seed.Contract1, tx);
                await ConfirmAsync(seed, remittance);
                break;
            case "confirmar só de contrato":
                await CreateAsync(seed, line, seed.Contract1);
                await ConfirmAsync(seed, remittance);
                break;
            case "conciliar": await ReconcileAsync(seed, line, tx, 10_000m); break;
            case "converter":
                await seed.AddReconciliationAsync(line, tx, 10_000m);
                Assert.Equal(1, await ConvertAsync(seed));
                break;
        }

        // O gatilho agiu: a remessa ficou com vínculo Active e o único firme é o da NF mãe, intocado.
        var active = (await seed.ReadLinksAsync())
            .Where(l => l.PurchaseInvoiceItemKey == line.Key && l.Status == FiscalCoverageStatus.Active).ToList();
        Assert.Equal(10_000m, active.Sum(l => l.Quantity));
        var firm = Assert.Single(Firms(seed));
        Assert.Equal(motherFirm.Key, firm.Key);
        AssertMotherFirm(firm, mother, motherLink, seed.Contract1);
    }

    // ---------- remessa: firme que já exista ----------

    private static FinancialDocument LooseFirm(PurchaseCoverageSeed seed, Guid linkKey) => new()
    {
        Key = Guid.NewGuid(), Code = "FN-SOLTO", CardCode = PurchaseCoverageSeed.Supplier, Direction = FinancialDirection.Payable,
        Nature = FinancialDocumentNature.Firm, Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31),
        NetAmount = FirmOfTenTons, OriginType = FinancialDocumentOrigin.PurchaseFiscalReconciliation, OriginKey = linkKey,
        OriginDocNumber = seed.Contract1.Code, PurchaseContractKey = seed.Contract1.Key, BranchCode = "01", Currency = CurrencyType.Brl,
    };

    private static async Task<(FiscalCoverageLink Link, FinancialDocument Firm)> RemittanceWithLooseFirmAsync(PurchaseCoverageSeed seed)
    {
        var (mother, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 30_000m);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var firm = LooseFirm(seed, link.Key);
        seed.Db.Context.FinancialDocuments.Add(firm);
        await seed.Db.SaveChangesAsync();
        return (link, firm);
    }

    [Fact]
    public async Task Sync_cancels_the_loose_firm_of_a_remittance_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (link, _) = await RemittanceWithLooseFirmAsync(seed);

        await FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueCoverageSyncAsync(link, "bia");
        await seed.Db.SaveChangesAsync();

        var firm = Assert.Single(Firms(seed));
        Assert.Equal((FinancialDocumentStatus.Canceled, PurchaseFirmPayableRules.LinkUndoneReason, "bia"),
            (firm.Status, firm.CancellationReason, firm.CanceledBy));
    }

    [Fact]
    public async Task Sync_refuses_to_drop_a_composed_firm_of_a_remittance_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (link, firm) = await RemittanceWithLooseFirmAsync(seed);
        await ComposeAsync(seed, firm);

        var refusal = await Assert.ThrowsAsync<DefaultException>(() =>
            FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueCoverageSyncAsync(link, "bia"));

        Assert.Equal(PurchaseFirmPayableRules.ComposedRefusal(firm.Code, "FN-PROV-1"), refusal.Message);
    }

    /// <summary>O firme da conciliação antiga não sobrevive na remessa, nem enquanto ela está Pendente.</summary>
    [Theory]
    [InlineData(InvoiceStatus.Confirmed)]
    [InlineData(InvoiceStatus.Pending)]
    public async Task Conversion_cancels_the_firm_the_old_reconciliation_left_on_a_remittance(InvoiceStatus status)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, _) = await seed.AddLinkedMotherAsync(seed.Contract1, 30_000m);
        var (_, line) = await InvoiceAsync(seed, Remittance, mother.Key, status);
        var old = await seed.AddReconciliationAsync(line, await seed.AddTransactionAsync(seed.Contract1, 10_000m), 10_000m);
        seed.Db.Context.FinancialDocuments.Add(LooseFirm(seed, old.Key));
        await seed.Db.SaveChangesAsync();

        Assert.Equal(1, await ConvertAsync(seed));

        Assert.Equal(status == InvoiceStatus.Confirmed ? FiscalCoverageStatus.Active : FiscalCoverageStatus.Pending,
            (await ReadLinkAsync(seed, old.Key)).Status);
        Assert.Equal(FinancialDocumentStatus.Canceled, Assert.Single(Firms(seed)).Status);
    }

    // ---------- NF mãe: morre com o vínculo ----------

    private static Task UndoAsync(PurchaseCoverageSeed seed, PurchaseInvoice mother, Guid linkKey, string path) => path switch
    {
        "estornar vínculo" => new FiscalCoverageReverseLinkService(seed.Db.Context, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService()).ExecuteAsync(linkKey, "engano", "bia"),
        "cancelar" => FinancialDocumentTestServices.PurchaseCancel(seed.NewDb()).ExecuteAsync(mother.Key, "bia"),
        _ => FinancialDocumentTestServices.PurchaseReverse(seed.NewDb()).ExecuteAsync(mother.Key, "bia"),
    };

    [Theory]
    [InlineData("estornar vínculo")]
    [InlineData("cancelar")]
    [InlineData("estornar confirmação")]
    public async Task Undoing_the_mother_link_cancels_its_loose_firm(string path)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, linkKey, firm) = await MotherWithFirmAsync(seed);

        await UndoAsync(seed, mother, linkKey, path);

        Assert.Equal(FiscalCoverageStatus.Reversed, (await ReadLinkAsync(seed, linkKey)).Status);
        var canceled = Assert.Single(Firms(seed));
        Assert.Equal((firm.Key, FinancialDocumentStatus.Canceled, PurchaseFirmPayableRules.LinkUndoneReason, "bia"),
            (canceled.Key, canceled.Status, canceled.CancellationReason, canceled.CanceledBy));
    }

    /// <summary>Firme composto ou com baixa: a recusa de sempre dos vínculos comuns, e nada muda.</summary>
    [Theory]
    [InlineData("estornar vínculo", true)]
    [InlineData("cancelar", true)]
    [InlineData("estornar confirmação", true)]
    [InlineData("estornar vínculo", false)]
    [InlineData("cancelar", false)]
    [InlineData("estornar confirmação", false)]
    public async Task Mother_link_with_a_composed_or_settled_firm_is_not_undone(string path, bool composed)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, _, linkKey, firm) = await MotherWithFirmAsync(seed);
        if (composed)
            await ComposeAsync(seed, firm);
        else
        {
            (await seed.Db.Context.FinancialDocuments.SingleAsync(d => d.Key == firm.Key)).SettledAmount = 100m;
            await seed.Db.SaveChangesAsync();
            seed.Db.Context.ChangeTracker.Clear();
        }

        var refusal = await Assert.ThrowsAsync<DefaultException>(() => UndoAsync(seed, mother, linkKey, path));

        Assert.Contains(firm.Code!, refusal.Message);
        Assert.Equal(FiscalCoverageStatus.Active, (await ReadLinkAsync(seed, linkKey)).Status);
        Assert.Equal(firm.Key, Assert.Single(ActiveFirms(seed)).Key);
    }

    // ---------- sync repetido ----------

    [Fact]
    public async Task Syncing_a_saved_mother_link_twice_keeps_one_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, line) = await InvoiceAsync(seed, Mother);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, kind: FiscalCoverageKind.FutureDeliveryInvoice);

        Guid? firmKey = null;
        for (var i = 0; i < 2; i++)
        {
            await FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1").EnqueueCoverageSyncAsync(link, "ana");
            await seed.Db.SaveChangesAsync();

            var firm = Assert.Single(Firms(seed));
            AssertMotherFirm(firm, mother, link.Key, seed.Contract1);
            Assert.Equal(firmKey ??= firm.Key, firm.Key);
        }
    }

    // ---------- conciliação antiga (chave desligada) ----------

    /// <summary>
    /// Desligada a cobertura de compra não há entrega futura: o papel que ficou gravado não tira o firme do vínculo antigo.
    /// </summary>
    [Theory]
    [InlineData(None)]
    [InlineData(Mother)]
    [InlineData(Remittance)]
    public async Task Old_reconciliation_creates_the_firm_whatever_the_role(PurchaseFutureDeliveryRole role)
    {
        var seed = await FirmPayableSeed.CreateAsync(erp: "SAPB1");
        var tx = await seed.Fiscal.AddTransactionAsync(10_000m, contract: seed.Contract);
        var (invoice, line) = await seed.Fiscal.AddInvoiceAsync(30_000m, contract: seed.Contract);
        invoice.FutureDeliveryRole = role;
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();

        await seed.Reconciliation().SaveAsync([new FiscalReconciliationPairDto
        {
            PurchaseInvoiceItemKey = line.Key!.Value, StorageTransactionKey = tx.Key, Quantity = 10_000m,
        }], "ana");

        Assert.Single(seed.Context.PurchaseFiscalReconciliations.AsNoTracking());
        Assert.Single(seed.Context.FinancialDocuments.AsNoTracking(),
            d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation);
    }

    [Fact]
    public async Task Old_reconciliation_change_recalculates_the_firm_of_a_remittance()
    {
        var seed = await FirmPayableSeed.CreateAsync(erp: "SAPB1");
        var c = await seed.ConciliateAsync();
        (await seed.Context.PurchaseInvoices.SingleAsync(i => i.Key == c.Invoice.Key)).FutureDeliveryRole = Remittance;
        await seed.Db.SaveChangesAsync();

        await seed.SaveLinkAsync(c, 15_000m);

        var firm = await seed.ReloadAsync(c.Firm!.Key);
        Assert.Equal((FinancialDocumentStatus.Open, 29_592.50m), (firm.Status, firm.NetAmount));
    }

    // ---------- cancelar o título à mão ----------

    /// <summary>O firme da NF mãe aponta o Documento de Entrada; o do vínculo comum mantém o texto de sempre.</summary>
    [Theory]
    [InlineData(true, "Este título nasceu da cobertura fiscal da NF mãe. Estorne o vínculo no Documento de Entrada para cancelá-lo.")]
    [InlineData(false, "Título firme nasce e morre com o vínculo da Conciliação Fiscal de Compras: desfaça o vínculo para cancelá-lo.")]
    public async Task Manual_cancel_points_to_where_the_link_is_undone(bool ofMother, string message)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, ofMother ? Mother : None);
        await CreateAsync(seed, line, seed.Contract1, ofMother ? null : await seed.AddTransactionAsync(seed.Contract1, 10_000m));
        var firm = Assert.Single(ActiveFirms(seed));

        var refusal = await Assert.ThrowsAsync<ApplicationException>(() =>
            new FinancialDocumentsCancelService(seed.Db).ExecuteAsync(firm.Key, "teste", "ana"));

        Assert.Equal(message, refusal.Message);
        Assert.Equal(firm.Key, Assert.Single(ActiveFirms(seed)).Key);
    }

    [Fact]
    public void Mother_link_of_a_title_translates_to_sql()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

        var sql = FinancialDocumentsCancelService.MotherLinkOf(context, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[Kind] = 5", sql);
        Assert.Contains("[Key] = @", sql);
    }

    // ---------- linha da NF mãe editada: o firme acompanha ----------

    [Fact]
    public async Task Value_change_on_the_mother_line_recalculates_its_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line, _, firm) = await MotherWithFirmAsync(seed);

        var db = seed.NewDb();
        (await db.Context.PurchaseInvoicesItems.SingleAsync(l => l.Key == line.Key)).UnitPrice = 3m;
        await db.SaveChangesAsync();

        // (90.000 + 300 − 900) ÷ 30.000 kg × 10.000 kg
        var changed = Assert.Single(ActiveFirms(seed));
        Assert.Equal((firm.Key, 29_800m), (changed.Key, changed.NetAmount));
    }

    [Fact]
    public async Task Mother_line_without_usage_cancels_the_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line, _, _) = await MotherWithFirmAsync(seed);

        var db = seed.NewDb();
        (await db.Context.PurchaseInvoicesItems.SingleAsync(l => l.Key == line.Key)).UsageCode = null;
        await db.SaveChangesAsync();

        var firm = Assert.Single(Firms(seed));
        Assert.Equal((FinancialDocumentStatus.Canceled, PurchaseFirmPayableRules.NatureWithoutFinancialReason),
            (firm.Status, firm.CancellationReason));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Links_based_on_a_line_translate_to_sql(bool ownLinks)
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

        var sql = PurchaseFiscalReconciliationCleanupInterceptor.LinksBasedOnLine(context, Guid.NewGuid(), ownLinks).ToQueryString();

        foreach (var part in new[] { "[FutureDeliveryRole]", "[Kind]", "[StorageTransactionKey]", "[ProducerInvoiceItemKey] = ",
                     "[Side] = 1", "[Status] <> 2" })
            Assert.Contains(part, sql);
        Assert.Equal(ownLinks, sql.Contains("[PurchaseInvoiceItemKey] = @"));
    }
}
