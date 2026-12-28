using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>GAC-1226 fatia 4: grupos de produtor rural na configuração da integração SAP.</summary>
public class SapIntegrationSettingsServiceTests
{
    private static SapIntegrationSettingsModel Model(string? groups) =>
        new() { InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 15, RuralProducerGroupCodes = groups };

    [Fact]
    public async Task Save_normalizes_the_group_codes()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());

        var saved = await service.SaveAsync(Model("114, 112,113,112"));

        Assert.Equal("112,113,114", saved.RuralProducerGroupCodes);
    }

    [Fact]
    public async Task Save_refuses_a_non_numeric_group()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(Model("abc")));
        Assert.Equal("Informe os grupos de produtor rural pelos códigos do SAP.", e.Message);
    }

    [Fact]
    public async Task Save_without_the_field_keeps_the_stored_groups()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        await service.SaveAsync(Model("112"));

        var saved = await service.SaveAsync(Model(null));

        Assert.Equal("112", saved.RuralProducerGroupCodes);
    }

    [Fact]
    public async Task Get_without_a_row_has_no_groups()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());

        Assert.Null((await service.GetAsync()).RuralProducerGroupCodes);
    }

    private static SapIntegrationSettingsModel Base() =>
        new() { InvoiceSyncEnabled = true, InvoiceSyncIntervalMinutes = 15 };

    [Fact]
    public async Task Get_defaults_for_the_coverage_fields()
    {
        var got = await new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).GetAsync();

        Assert.False(got.FiscalCoverageEnabled);
        Assert.Null(got.FiscalCoverageStartDate);
        Assert.False(got.AdvanceBillingEnabled);
        Assert.True(got.CoverageRequireSameItem);
        Assert.Equal(0m, got.CoverageToleranceQuantity);
        Assert.Equal(0m, got.CoverageToleranceAmount);
        Assert.Equal(24, got.NfeCancellationDeadlineHours);
        Assert.Equal(SapIntegrationSettings.DefaultCancellationWarningText, got.NfeCancellationWarningText);
    }

    [Fact]
    public async Task Save_refuses_enabling_coverage_without_a_start_date()
    {
        var model = Base();
        model.FiscalCoverageEnabled = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).SaveAsync(model));
        Assert.Equal("Informe a data de início da cobertura fiscal.", e.Message);
    }

    [Fact]
    public async Task Save_refuses_advance_billing_without_coverage()
    {
        var model = Base();
        model.AdvanceBillingEnabled = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).SaveAsync(model));
        Assert.Equal("A emissão de NF antes da expedição exige a cobertura fiscal ligada.", e.Message);
    }

    [Fact]
    public async Task Save_refuses_changing_the_start_date_once_a_link_exists()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = new SapIntegrationSettingsService(db);
        var model = Base();
        model.FiscalCoverageEnabled = true;
        model.FiscalCoverageStartDate = new DateTime(2026, 12, 1);
        await service.SaveAsync(model);

        // Com a data igual, regravar passa; com vínculo, trocar a data não.
        db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink { CreatedBy = "t" });
        await db.SaveChangesAsync();
        await service.SaveAsync(model);

        model.FiscalCoverageStartDate = new DateTime(2026, 12, 2);
        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(model));
        Assert.Equal("A data de início não pode mudar: já existem vínculos de cobertura fiscal.", e.Message);
    }

    [Fact]
    public async Task Save_allows_changing_the_start_date_while_there_is_no_link()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        var model = Base();
        model.FiscalCoverageEnabled = true;
        model.FiscalCoverageStartDate = new DateTime(2026, 12, 1);
        await service.SaveAsync(model);

        model.FiscalCoverageStartDate = new DateTime(2026, 12, 5);
        var saved = await service.SaveAsync(model);

        Assert.Equal(new DateTime(2026, 12, 5), saved.FiscalCoverageStartDate);
    }

    [Fact]
    public async Task Save_keeps_stored_coverage_fields_when_they_come_null()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        var model = Base();
        model.FiscalCoverageEnabled = true;
        model.FiscalCoverageStartDate = new DateTime(2026, 12, 1);
        model.AdvanceBillingEnabled = true;
        model.CoverageRequireSameItem = false;
        model.CoverageToleranceQuantity = 1.5m;
        model.CoverageToleranceAmount = 0.05m;
        model.NfeCancellationDeadlineHours = 48;
        model.NfeCancellationWarningText = "Aviso próprio";
        await service.SaveAsync(model);

        var saved = await service.SaveAsync(Base());

        Assert.True(saved.FiscalCoverageEnabled);
        Assert.Equal(new DateTime(2026, 12, 1), saved.FiscalCoverageStartDate);
        Assert.True(saved.AdvanceBillingEnabled);
        Assert.False(saved.CoverageRequireSameItem);
        Assert.Equal(1.5m, saved.CoverageToleranceQuantity);
        Assert.Equal(0.05m, saved.CoverageToleranceAmount);
        Assert.Equal(48, saved.NfeCancellationDeadlineHours);
        Assert.Equal("Aviso próprio", saved.NfeCancellationWarningText);
    }

    [Theory]
    [InlineData(-0.001, 0, 24)]
    [InlineData(0, -0.01, 24)]
    [InlineData(0, 0, 0)]
    public async Task Save_refuses_negative_tolerance_or_deadline_below_one(double quantity, double amount, int hours)
    {
        var model = Base();
        model.CoverageToleranceQuantity = (decimal)quantity;
        model.CoverageToleranceAmount = (decimal)amount;
        model.NfeCancellationDeadlineHours = hours;

        await Assert.ThrowsAsync<DefaultException>(() => new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).SaveAsync(model));
    }

    /// <summary>Revisão final B4: o aviso cabe na coluna (NVARCHAR(1000)); acima disso, recusa de negócio, não erro 500.</summary>
    [Fact]
    public async Task Save_refuses_a_warning_text_above_1000_characters()
    {
        var model = Base();
        model.NfeCancellationWarningText = new string('a', 1001);

        var e = await Assert.ThrowsAsync<DefaultException>(() => new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).SaveAsync(model));
        Assert.Equal("O aviso de cancelamento deve ter no máximo 1000 caracteres.", e.Message);

        model.NfeCancellationWarningText = "  " + new string('a', 1000) + "  ";
        var saved = await new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).SaveAsync(model);
        Assert.Equal(1000, saved.NfeCancellationWarningText!.Length);
    }

    [Fact]
    public void ParseGroupCodes_ignores_what_is_not_a_number() =>
        Assert.Equal(new HashSet<short> { 112, 113 }, SapIntegrationSettingsService.ParseGroupCodes("112,113,x"));

    [Fact]
    public async Task Adjustments_require_coverage_on()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        var model = Base();
        model.FiscalAdjustmentsEnabled = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(model));
        Assert.Equal("Os ajustes fiscais exigem a cobertura fiscal ligada.", e.Message);
    }

    [Fact]
    public async Task Adjustments_save_with_coverage_on_and_null_keeps_them()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        var model = Base();
        model.FiscalCoverageEnabled = true;
        model.FiscalCoverageStartDate = new DateTime(2026, 12, 1);
        model.FiscalAdjustmentsEnabled = true;
        Assert.True((await service.SaveAsync(model)).FiscalAdjustmentsEnabled);

        Assert.True((await service.SaveAsync(Base())).FiscalAdjustmentsEnabled);
    }

    [Fact]
    public async Task Turning_coverage_off_with_adjustments_on_is_refused()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        var model = Base();
        model.FiscalCoverageEnabled = true;
        model.FiscalCoverageStartDate = new DateTime(2026, 12, 1);
        model.FiscalAdjustmentsEnabled = true;
        await service.SaveAsync(model);

        var off = Base();
        off.FiscalCoverageEnabled = false;
        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(off));
        Assert.Equal("Os ajustes fiscais exigem a cobertura fiscal ligada.", e.Message);
    }

    private static SapIntegrationSettingsModel SaleOn()
    {
        var model = Base();
        model.FiscalCoverageEnabled = true;
        model.FiscalCoverageStartDate = new DateTime(2026, 12, 1);
        return model;
    }

    [Fact]
    public async Task Get_defaults_for_the_purchase_coverage_fields()
    {
        var got = await new SapIntegrationSettingsService(TestDb.CreateUnitOfWork()).GetAsync();

        Assert.False(got.PurchaseCoverageEnabled);
        Assert.Null(got.PurchaseCoverageStartDate);
    }

    [Fact]
    public async Task Purchase_coverage_without_a_start_date_is_refused()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        await service.SaveAsync(SaleOn());
        var model = Base();
        model.PurchaseCoverageEnabled = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(model));
        Assert.Equal("Informe a data de início da cobertura fiscal de compra.", e.Message);
    }

    [Fact]
    public async Task Purchase_coverage_requires_sale_coverage_on()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        var model = Base();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(model));
        Assert.Equal("A cobertura fiscal de compra exige a cobertura fiscal ligada.", e.Message);
    }

    [Fact]
    public async Task Turning_sale_coverage_off_with_purchase_on_is_refused()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(), configuration: WithAddonConnection());
        var model = SaleOn();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);
        await service.SaveAsync(model);

        var off = Base();
        off.FiscalCoverageEnabled = false;
        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(off));
        Assert.Equal("A cobertura fiscal de compra exige a cobertura fiscal ligada.", e.Message);
    }

    [Fact]
    public async Task Purchase_start_date_is_saved_without_time_and_null_keeps_it()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(), configuration: WithAddonConnection());
        var model = SaleOn();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 3, 14, 30, 0);

        var saved = await service.SaveAsync(model);
        Assert.True(saved.PurchaseCoverageEnabled);
        Assert.Equal(new DateTime(2026, 12, 3), saved.PurchaseCoverageStartDate);

        var kept = await service.SaveAsync(Base());
        Assert.True(kept.PurchaseCoverageEnabled);
        Assert.Equal(new DateTime(2026, 12, 3), kept.PurchaseCoverageStartDate);
    }

    [Fact]
    public async Task Purchase_start_date_changes_freely_even_with_purchase_and_sale_links()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = new SapIntegrationSettingsService(db, configuration: WithAddonConnection());
        var model = SaleOn();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);
        await service.SaveAsync(model);
        db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink { CreatedBy = "t", Side = FiscalCoverageSide.Purchase });
        await db.SaveChangesAsync();

        var change = Base();
        change.PurchaseCoverageStartDate = new DateTime(2026, 12, 9);
        var saved = await service.SaveAsync(change);

        Assert.Equal(new DateTime(2026, 12, 9), saved.PurchaseCoverageStartDate);
    }

    [Fact]
    public async Task Sale_start_date_rule_ignores_purchase_links()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = new SapIntegrationSettingsService(db, configuration: WithAddonConnection());
        await service.SaveAsync(SaleOn());
        db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink { CreatedBy = "t", Side = FiscalCoverageSide.Purchase });
        await db.SaveChangesAsync();

        var change = SaleOn();
        change.FiscalCoverageStartDate = new DateTime(2026, 12, 2);
        var saved = await service.SaveAsync(change);

        Assert.Equal(new DateTime(2026, 12, 2), saved.FiscalCoverageStartDate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Turning_purchase_coverage_off_is_refused_when_purchase_bindings_exist(bool withPlan)
    {
        var db = TestDb.CreateUnitOfWork();
        var service = new SapIntegrationSettingsService(db, configuration: WithAddonConnection());
        var model = SaleOn();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);
        await service.SaveAsync(model);
        if (withPlan)
            db.Context.PurchaseCoveragePlans.Add(new PurchaseCoveragePlan { CreatedBy = "t" });
        else
            db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink { CreatedBy = "t", Side = FiscalCoverageSide.Purchase });
        await db.SaveChangesAsync();

        var off = Base();
        off.PurchaseCoverageEnabled = false;
        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(off));
        Assert.Equal("A cobertura fiscal de compra não pode ser desligada: já existem vínculos de compra.", e.Message);
    }

    [Fact]
    public async Task Turning_purchase_coverage_off_is_allowed_with_only_sale_links()
    {
        var db = TestDb.CreateUnitOfWork();
        var service = new SapIntegrationSettingsService(db, configuration: WithAddonConnection());
        var model = SaleOn();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);
        await service.SaveAsync(model);
        db.Context.FiscalCoverageLinks.Add(new FiscalCoverageLink { CreatedBy = "t" });
        await db.SaveChangesAsync();

        var off = Base();
        off.PurchaseCoverageEnabled = false;

        Assert.False((await service.SaveAsync(off)).PurchaseCoverageEnabled);
    }

    private static IConfiguration WithAddonConnection() =>
        TestConfiguration.With(("ConnectionStrings:SapFiscalAddonDB", "Server=fake;Database=fake"));

    private static SapIntegrationSettingsModel PurchaseOn()
    {
        var model = SaleOn();
        model.PurchaseCoverageEnabled = true;
        model.PurchaseCoverageStartDate = new DateTime(2026, 12, 1);
        return model;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Purchase_coverage_requires_addon_connection(string? connection)
    {
        var db = TestDb.CreateUnitOfWork();
        var service = new SapIntegrationSettingsService(db,
            configuration: TestConfiguration.With(("ConnectionStrings:SapFiscalAddonDB", connection)));

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.SaveAsync(PurchaseOn()));

        Assert.Equal("A cobertura fiscal de compra exige a conexão com o banco do add-on fiscal (SapFiscalAddonDB).", e.Message);
        db.Context.ChangeTracker.Clear();
        Assert.False((await service.GetAsync()).PurchaseCoverageEnabled);
    }

    [Fact]
    public async Task Purchase_coverage_saves_with_connection_present()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(), configuration: WithAddonConnection());

        Assert.True((await service.SaveAsync(PurchaseOn())).PurchaseCoverageEnabled);
    }

    [Fact]
    public async Task Without_purchase_coverage_the_addon_connection_is_not_required()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(), configuration: TestConfiguration.Empty());

        Assert.True((await service.SaveAsync(SaleOn())).FiscalCoverageEnabled);
    }

    // ---------------------------------------------------------------- utilizações padrão da entrega futura (GAC-1226 parte B)

    private static SapIntegrationSettingsModel Usages(int? mother, int? remittance)
    {
        var model = Base();
        model.FutureDeliveryMotherUsageCode = mother;
        model.FutureDeliveryRemittanceUsageCode = remittance;
        return model;
    }

    [Fact]
    public async Task Future_delivery_usages_are_optional_saved_and_kept_when_omitted()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        Assert.Null((await service.GetAsync()).FutureDeliveryMotherUsageCode);

        await service.SaveAsync(Usages(101, 102));
        var kept = await service.SaveAsync(Base());

        Assert.Equal((101, 102), (kept.FutureDeliveryMotherUsageCode, kept.FutureDeliveryRemittanceUsageCode));
    }

    [Fact]
    public async Task Future_delivery_usages_set_to_null_are_cleared_one_by_one()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork());
        await service.SaveAsync(Usages(101, 102));
        var model = Base();
        model.FutureDeliveryRemittanceUsageCode = null;

        var saved = await service.SaveAsync(model);

        Assert.Equal((101, (int?)null), (saved.FutureDeliveryMotherUsageCode, saved.FutureDeliveryRemittanceUsageCode));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(null, -5)]
    public async Task Future_delivery_usages_must_be_positive(int? mother, int? remittance)
    {
        var db = TestDb.CreateUnitOfWork();

        var e = await Assert.ThrowsAsync<DefaultException>(
            () => new SapIntegrationSettingsService(db).SaveAsync(Usages(mother, remittance)));

        Assert.Equal("O código da utilização da entrega futura deve ser maior que zero.", e.Message);
        db.Context.ChangeTracker.Clear();
        Assert.Empty(db.Context.SapIntegrationSettings);
    }

    /// <summary>Como os outros campos da cobertura de compra: com a chave desligada, fica gravado.</summary>
    [Fact]
    public async Task Turning_purchase_coverage_off_keeps_the_future_delivery_usages()
    {
        var service = new SapIntegrationSettingsService(TestDb.CreateUnitOfWork(), configuration: WithAddonConnection());
        var on = PurchaseOn();
        on.FutureDeliveryMotherUsageCode = 101;
        await service.SaveAsync(on);
        var off = Base();
        off.PurchaseCoverageEnabled = false;

        var saved = await service.SaveAsync(off);

        Assert.False(saved.PurchaseCoverageEnabled);
        Assert.Equal(101, saved.FutureDeliveryMotherUsageCode);
    }
}
