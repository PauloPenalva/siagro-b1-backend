using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Com um lançamento pendente no SAP, o papel de entrega futura e a NF mãe ficam travados (GAC-1226 parte B): a adoção da
/// nota já lançada não confere a marca nem a referência.
/// </summary>
public class SapPurchaseInvoiceFutureDeliveryUpdateLockTests
{
    private sealed class NoRuralProducer()
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(false);
    }

    private static PurchaseInvoicesUpdateService Update(PurchaseInvoiceSapScenario s) =>
        new(s.Db, PurchaseNfeTestSeed.Partners(), new FakeItemService(new Dictionary<string, string> { ["TRIGO"] = "TRIGO EM GRAOS" }),
            TaxTestServices.PurchaseApply(s.Db, PurchaseNfeTestSeed.Partners(), "SAPB1"), erp: s.Service(),
            futureDelivery: new PurchaseFutureDeliveryRules(s.Db, TestConfiguration.Erp("SAPB1"), PurchaseNfeTestSeed.Partners(),
                new NoRuralProducer()));

    private static async Task<PurchaseInvoiceSapScenario> ScenarioAsync(bool purchaseCoverage = true)
    {
        var s = await CreateAsync();
        s.Db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = purchaseCoverage,
            PurchaseCoverageStartDate = new DateTime(2026, 1, 1),
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        return s;
    }

    private static async Task<Guid> MotherAsync(PurchaseInvoiceSapScenario s, string number)
    {
        var mother = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = number, InvoiceType = PurchaseInvoiceType.Normal, InvoiceStatus = InvoiceStatus.Confirmed,
            FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother, SapDocEntry = 9001,
        };
        mother.AddItem(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "TRIGO", ItemName = "TRIGO EM GRAOS", UnitOfMeasureCode = "KG", Quantity = 5000m,
            UnitPrice = 1.5m, UsageCode = s.PurchaseUsage,
        });
        s.Db.Context.PurchaseInvoices.Add(mother);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        return mother.Key;
    }

    private static async Task OpenCycleAsync(PurchaseInvoiceSapScenario s)
    {
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "A1B2C3D4E5F6", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
    }

    /// <summary>O documento do cenário com o papel e a NF mãe pedidos, gravados antes.</summary>
    private static Task StoreAsync(PurchaseInvoiceSapScenario s, PurchaseFutureDeliveryRole role, Guid? mother) =>
        s.UpdateAsync(d =>
        {
            d.FutureDeliveryRole = role;
            d.PurchaseInvoiceOriginKey = mother;
        });

    private static async Task<(PurchaseFutureDeliveryRole, Guid?)> StoredAsync(PurchaseInvoiceSapScenario s)
    {
        var saved = await s.LoadAsync();
        return (saved.FutureDeliveryRole, saved.PurchaseInvoiceOriginKey);
    }

    /// <summary>Grava o documento pelo serviço de alteração, trocando o papel e a NF mãe do corpo.</summary>
    private static async Task SaveAsync(PurchaseInvoiceSapScenario s, PurchaseFutureDeliveryRole role, Guid? mother,
        string? comments = null)
    {
        var document = await s.LoadAsync();
        document.FutureDeliveryRole = role;
        document.PurchaseInvoiceOriginKey = mother;
        document.Comments = comments ?? document.Comments;
        await Update(s).ExecuteAsync(s.Key, document, "tester");
    }

    [Theory]
    [InlineData("noneToMother")]
    [InlineData("noneToRemittance")]
    [InlineData("motherAToB")]
    public async Task Role_and_mother_are_frozen_while_a_cycle_is_open(string change)
    {
        var s = await ScenarioAsync();
        var a = await MotherAsync(s, "DE000001");
        var b = await MotherAsync(s, "DE000002");
        var before = change == "motherAToB"
            ? (PurchaseFutureDeliveryRole.Remittance, (Guid?)a)
            : (PurchaseFutureDeliveryRole.None, (Guid?)null);
        await StoreAsync(s, before.Item1, before.Item2);
        await OpenCycleAsync(s);
        var (role, mother) = change switch
        {
            "noneToMother" => (PurchaseFutureDeliveryRole.Mother, (Guid?)null),
            "noneToRemittance" => (PurchaseFutureDeliveryRole.Remittance, (Guid?)null),
            _ => (PurchaseFutureDeliveryRole.Remittance, (Guid?)b),
        };

        var e = await Assert.ThrowsAsync<DefaultException>(() => SaveAsync(s, role, mother));

        Assert.Equal(PurchaseInvoicesUpdateService.OpenSapCycleMessage, e.Message);
        Assert.Equal(before, await StoredAsync(s));
    }

    [Theory]
    [InlineData(PurchaseFutureDeliveryRole.None)]
    [InlineData(PurchaseFutureDeliveryRole.Mother)]
    [InlineData(PurchaseFutureDeliveryRole.Remittance)]
    public async Task Save_that_keeps_role_and_mother_is_accepted_with_a_cycle_open(PurchaseFutureDeliveryRole role)
    {
        var s = await ScenarioAsync();
        Guid? mother = role == PurchaseFutureDeliveryRole.Remittance ? await MotherAsync(s, "DE000001") : null;
        await StoreAsync(s, role, mother);
        await OpenCycleAsync(s);

        await SaveAsync(s, role, mother, "observação nova");

        Assert.Equal("observação nova", (await s.LoadAsync()).Comments);
        Assert.Equal((role, mother), await StoredAsync(s));
    }

    [Theory]
    [InlineData(PurchaseFutureDeliveryRole.Mother)]
    [InlineData(PurchaseFutureDeliveryRole.Remittance)]
    public async Task Without_a_cycle_the_role_changes_as_before(PurchaseFutureDeliveryRole role)
    {
        var s = await ScenarioAsync();
        Guid? mother = role == PurchaseFutureDeliveryRole.Remittance ? await MotherAsync(s, "DE000001") : null;

        await SaveAsync(s, role, mother);

        Assert.Equal((role, mother), await StoredAsync(s));
    }

    [Fact]
    public async Task Without_a_cycle_the_mother_changes_as_before()
    {
        var s = await ScenarioAsync();
        var a = await MotherAsync(s, "DE000001");
        var b = await MotherAsync(s, "DE000002");
        await StoreAsync(s, PurchaseFutureDeliveryRole.Remittance, a);

        await SaveAsync(s, PurchaseFutureDeliveryRole.Remittance, b);

        Assert.Equal((PurchaseFutureDeliveryRole.Remittance, (Guid?)b), await StoredAsync(s));
    }

    [Fact]
    public async Task Feature_off_refuses_nothing_new_with_a_cycle_open()
    {
        var s = await ScenarioAsync(purchaseCoverage: false);
        var a = await MotherAsync(s, "DE000001");
        await OpenCycleAsync(s);

        await SaveAsync(s, PurchaseFutureDeliveryRole.Mother, a);

        // Desligada, o papel não é gravado e o ponteiro segue como sempre.
        Assert.Equal((PurchaseFutureDeliveryRole.None, (Guid?)a), await StoredAsync(s));
    }
}
