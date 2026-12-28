using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.PurchaseFutureDelivery;

/// <summary>GAC-1226 parte B: modelo da entrega futura na compra (papel no documento, novo tipo de vínculo, naturezas).</summary>
public class PurchaseFutureDeliveryModelTests
{
    /// <summary>Modelo relacional com o provider SqlServer; nenhuma conexão é aberta.</summary>
    private static AppDbContext ModelOnlyContext() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=model-inspection-only;Database=none").Options);

    private static IProperty Property<T>(AppDbContext context, string name) =>
        context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(T))!.FindProperty(name)!;

    [Fact]
    public void Role_values_and_new_link_kind_are_stable()
    {
        Assert.Equal((0, 1, 2), ((int)PurchaseFutureDeliveryRole.None, (int)PurchaseFutureDeliveryRole.Mother,
            (int)PurchaseFutureDeliveryRole.Remittance));
        Assert.Equal(5, (int)FiscalCoverageKind.FutureDeliveryInvoice);
    }

    [Fact]
    public void New_documents_and_inbox_rows_start_without_a_role()
    {
        Assert.Equal(PurchaseFutureDeliveryRole.None, new PurchaseInvoice { CardCode = "F" }.FutureDeliveryRole);
        Assert.Equal(PurchaseFutureDeliveryRole.None,
            new ReceivedDfe { BranchCode = "01", AccessKey = "1" }.FutureDeliveryRole);
    }

    [Theory]
    [InlineData(typeof(PurchaseInvoice))]
    [InlineData(typeof(ReceivedDfe))]
    public void Role_column_is_required_and_defaults_to_none(Type entity)
    {
        using var context = ModelOnlyContext();

        var property = context.GetService<IDesignTimeModel>().Model.FindEntityType(entity)!.FindProperty("FutureDeliveryRole")!;

        Assert.False(property.IsNullable);
        Assert.Equal(PurchaseFutureDeliveryRole.None, property.GetDefaultValue());
    }

    [Fact]
    public void Closing_columns_and_usage_codes_are_optional()
    {
        using var context = ModelOnlyContext();

        Assert.True(Property<PurchaseInvoice>(context, "FutureDeliveryClosedAt").IsNullable);
        var by = Property<PurchaseInvoice>(context, "FutureDeliveryClosedBy");
        var reason = Property<PurchaseInvoice>(context, "FutureDeliveryClosedReason");
        Assert.Equal((true, "VARCHAR(100)"), (by.IsNullable, by.GetColumnType()));
        Assert.Equal((true, "VARCHAR(500)"), (reason.IsNullable, reason.GetColumnType()));
        Assert.Equal(typeof(int?), Property<SapIntegrationSettings>(context, "FutureDeliveryMotherUsageCode").ClrType);
        Assert.Equal(typeof(int?), Property<SapIntegrationSettings>(context, "FutureDeliveryRemittanceUsageCode").ClrType);
    }

    /// <summary>
    /// O InMemory não aplica CHECK: a garantia é sobre o SQL do modelo. O lado Compra não olha o tipo do vínculo nem exige
    /// romaneio, então o vínculo da NF mãe (<c>Kind = FutureDeliveryInvoice</c>, sem romaneio) passa.
    /// </summary>
    [Fact]
    public void Link_check_constraint_accepts_a_purchase_future_delivery_link_without_storage_transaction()
    {
        using var context = ModelOnlyContext();
        var type = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(FiscalCoverageLink))!;

        var sql = type.GetCheckConstraints().Single(c => c.Name == "CK_FISCAL_COVERAGE_LINKS_Side").Sql;
        var purchaseSide = sql[sql.IndexOf("[Side] = 1", StringComparison.Ordinal)..];

        Assert.DoesNotContain("[Kind]", sql);
        Assert.DoesNotContain("[StorageTransactionKey]", purchaseSide);
        Assert.DoesNotContain(type.GetIndexes(), i => i.GetFilter()?.Contains("[Kind]") == true);
    }

    [Theory]
    [InlineData("PurchaseInvoices")]
    [InlineData("SapReceivedDfes")]
    public void Edm_exposes_the_role_as_an_enum(string entitySet)
    {
        var builder = new ODataConventionModelBuilder { Namespace = "SIAGROB1" };
        builder.ConfigureODataEntities();
        var model = builder.GetEdmModel();

        var property = model.EntityContainer.FindEntitySet(entitySet)!.EntityType.FindProperty("FutureDeliveryRole");

        var enumType = Assert.IsAssignableFrom<IEdmEnumType>(property?.Type.Definition);
        Assert.Equal(["None", "Mother", "Remittance"], enumType.Members.Select(m => m.Name));
    }

    // --- quem grava o quê ---

    private static PurchaseInvoicesUpdateService Update(UnitOfWork db) =>
        new(db, new FakeBusinessPartnerService(), new FakeItemService(), TaxTestServices.InactivePurchaseApply(db),
            futureDelivery: Rules(db));

    /// <summary>Cobertura de compra ligada em SAPB1: sem ela o papel não é gravado (tarefa 2).</summary>
    private static async Task<UnitOfWork> EnabledDbAsync()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = true,
            PurchaseCoverageStartDate = new DateTime(2026, 12, 1),
        });
        await db.SaveChangesAsync();
        return db;
    }

    private static PurchaseFutureDeliveryRules Rules(UnitOfWork db) => new(db, TestConfiguration.Erp("SAPB1"),
        new FakeBusinessPartnerService(), new PurchaseFutureDeliverySeed.FakeRuralProducerRule(false));

    private static PurchaseInvoice Invoice()
    {
        var invoice = new PurchaseInvoice { Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F1" };
        invoice.AddItem(new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), ItemCode = "TRIGO", UnitOfMeasureCode = "KG", Quantity = 1000m, UnitPrice = 1.5m,
        });
        return invoice;
    }

    private static void ScribbleClosing(PurchaseInvoice invoice)
    {
        invoice.FutureDeliveryClosedAt = new DateTime(2026, 12, 1);
        invoice.FutureDeliveryClosedBy = "api";
        invoice.FutureDeliveryClosedReason = "escrito pela API";
    }

    private static async Task<PurchaseInvoice> LoadAsync(UnitOfWork db, Guid key) =>
        await db.Context.PurchaseInvoices.AsNoTracking().SingleAsync(i => i.Key == key);

    [Fact]
    public async Task Create_keeps_the_role_and_never_stores_the_closing_from_the_body()
    {
        var db = await EnabledDbAsync();
        var invoice = Invoice();
        invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        ScribbleClosing(invoice);

        await new PurchaseInvoicesCreateService(db, new FakeBusinessPartnerService(), new FakeItemService(),
            TaxTestServices.InactivePurchaseApply(db), new FakeDocNumberSequenceService(),
            futureDelivery: Rules(db)).ExecuteAsync(invoice, "tester");

        db.Context.ChangeTracker.Clear();
        var saved = await LoadAsync(db, invoice.Key);
        Assert.Equal(PurchaseFutureDeliveryRole.Mother, saved.FutureDeliveryRole);
        Assert.Null(saved.FutureDeliveryClosedAt);
        Assert.Null(saved.FutureDeliveryClosedBy);
        Assert.Null(saved.FutureDeliveryClosedReason);
    }

    /// <summary>PATCH entrega a própria entidade rastreada; o que o cliente escreveu no encerramento volta ao gravado.</summary>
    [Fact]
    public async Task Patch_never_changes_the_stored_closing()
    {
        var db = await EnabledDbAsync();
        var invoice = Invoice();
        invoice.FutureDeliveryClosedAt = new DateTime(2026, 11, 30);
        invoice.FutureDeliveryClosedBy = "fiscal";
        invoice.FutureDeliveryClosedReason = "saldo não será entregue";
        db.Context.PurchaseInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        var tracked = await db.Context.PurchaseInvoices.Include(i => i.Items).SingleAsync(i => i.Key == invoice.Key);
        ScribbleClosing(tracked);

        await Update(db).ExecuteAsync(invoice.Key, tracked, "tester");

        db.Context.ChangeTracker.Clear();
        var saved = await LoadAsync(db, invoice.Key);
        Assert.Equal(new DateTime(2026, 11, 30), saved.FutureDeliveryClosedAt);
        Assert.Equal("fiscal", saved.FutureDeliveryClosedBy);
        Assert.Equal("saldo não será entregue", saved.FutureDeliveryClosedReason);
    }

    [Fact]
    public async Task Update_writes_the_role_sent_in_the_body()
    {
        var db = await EnabledDbAsync();
        var invoice = Invoice();
        db.Context.PurchaseInvoices.Add(invoice);
        await db.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        var incoming = Invoice();
        incoming.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
        incoming.Items.Single().Key = invoice.Items.Single().Key;

        await Update(db).ExecuteAsync(invoice.Key, incoming, "tester");

        db.Context.ChangeTracker.Clear();
        Assert.Equal(PurchaseFutureDeliveryRole.Remittance, (await LoadAsync(db, invoice.Key)).FutureDeliveryRole);
    }
}
