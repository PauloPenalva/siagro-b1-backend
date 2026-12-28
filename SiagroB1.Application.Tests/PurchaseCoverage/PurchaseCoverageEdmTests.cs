using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// O EDM real do serviço para a cobertura fiscal de compra (GAC-1226 A1, Tarefa 15): o frontend chama funções e ações pelo
/// nome, com estes parâmetros, e lê estes tipos complexos. Mudar qualquer nome aqui quebra a tela.
/// </summary>
public class PurchaseCoverageEdmTests
{
    private static readonly IEdmModel Model = Build();

    private static IEdmModel Build()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();
        return builder.GetEdmModel();
    }

    private static IEdmFunction Function(string name) => Model.SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == name);

    private static IEdmAction Action(string name) => Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == name);

    private static List<(string Name, string Type)> Shape(IEdmOperation operation) =>
        operation.Parameters.Select(p => (p.Name, p.Type.FullName())).ToList();

    private static IEdmComplexType Complex(string name) => Model.SchemaElements.OfType<IEdmComplexType>().Single(t => t.Name == name);

    private static void AssertProperties(IEdmComplexType type, params string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), type.StructuralProperties().Select(p => p.Name).Order(StringComparer.Ordinal));

    private static void AssertTypes(IEdmComplexType type, params (string Name, string Type)[] expected) =>
        Assert.All(expected, e => Assert.Equal(e.Type, type.FindProperty(e.Name).Type.FullName()));

    private static IEdmComplexType ElementOf(IEdmComplexType type, string property)
    {
        var collection = type.FindProperty(property).Type;
        Assert.True(collection.IsCollection(), property);
        return (IEdmComplexType)collection.AsCollection().ElementType().Definition;
    }

    [Fact]
    public void Read_functions_have_the_declared_parameters_and_return_types()
    {
        var forInvoice = Function("PurchaseCoverageForInvoice");
        Assert.False(forInvoice.IsBound);
        Assert.Equal([("Key", "Edm.Guid")], Shape(forInvoice));
        Assert.Equal("PurchaseCoverageInvoiceDto", ((IEdmComplexType)forInvoice.ReturnType.Definition).Name);

        var forContract = Function("PurchaseCoverageForContract");
        Assert.Equal([("Key", "Edm.Guid")], Shape(forContract));
        Assert.Equal("PurchaseCoverageContractDto", ((IEdmComplexType)forContract.ReturnType.Definition).Name);

        var contracts = Function("PurchaseCoverageLinkableContracts");
        Assert.Equal([("Key", "Edm.Guid")], Shape(contracts));
        Assert.True(contracts.ReturnType.IsCollection());
        Assert.Equal("PurchaseCoverageContractOptionDto", ((IEdmComplexType)contracts.ReturnType.AsCollection().ElementType().Definition).Name);

        var deliveries = Function("PurchaseCoverageLinkableDeliveries");
        Assert.Equal([("Key", "Edm.Guid"), ("PurchaseContractKey", "Edm.Guid")], Shape(deliveries));
        Assert.True(deliveries.ReturnType.IsCollection());
        Assert.Equal("PurchaseCoverageDeliveryDto", ((IEdmComplexType)deliveries.ReturnType.AsCollection().ElementType().Definition).Name);
    }

    [Fact]
    public void Invoice_dto_exposes_the_exact_properties_and_nested_types()
    {
        var invoice = Complex("PurchaseCoverageInvoiceDto");
        AssertProperties(invoice, "Enabled", "Carrier", "Refusal", "CounterNoteKey", "CounterNoteNumber", "Lines", "Links", "Plans",
            "FutureDelivery");
        Assert.Equal("Edm.String", invoice.FindProperty("Carrier").Type.FullName());

        var line = ElementOf(invoice, "Lines");
        Assert.Equal("PurchaseCoverageLineDto", line.Name);
        AssertProperties(line, "PurchaseInvoiceItemKey", "ItemCode", "ItemName", "UnitOfMeasureCode", "QuantityKg", "Amount", "LinkedQuantity",
            "LinkedAmount", "AvailableQuantity", "AvailableAmount", "PurchaseContractKey", "ContractCode");
        Assert.True(line.FindProperty("QuantityKg").Type.IsNullable);
        AssertTypes(line, ("PurchaseInvoiceItemKey", "Edm.Guid"), ("QuantityKg", "Edm.Decimal"), ("Amount", "Edm.Decimal"), ("LinkedQuantity", "Edm.Decimal"),
            ("LinkedAmount", "Edm.Decimal"), ("AvailableQuantity", "Edm.Decimal"), ("AvailableAmount", "Edm.Decimal"), ("PurchaseContractKey", "Edm.Guid"));

        var link = ElementOf(invoice, "Links");
        Assert.Equal("PurchaseCoverageLinkDto", link.Name);
        AssertProperties(link, "Key", "PurchaseInvoiceItemKey", "PurchaseInvoiceKey", "InvoiceNumber", "TaxDocument", "InvoiceType",
            "PurchaseContractKey", "ContractCode", "StorageTransactionKey", "StorageTransactionCode", "Quantity", "Amount", "Kind", "Status", "Origin",
            "CreatedAt", "CreatedBy", "ReversedAt", "ReversedBy", "ReversalReason", "ReplacesLinkKey", "FirmDocumentCode");
        AssertTypes(link, ("Key", "Edm.Guid"), ("PurchaseInvoiceItemKey", "Edm.Guid"), ("PurchaseInvoiceKey", "Edm.Guid"), ("PurchaseContractKey", "Edm.Guid"),
            ("StorageTransactionKey", "Edm.Guid"), ("ReplacesLinkKey", "Edm.Guid"), ("Quantity", "Edm.Decimal"), ("Amount", "Edm.Decimal"));
        // Situação e origem são enum no EDM, como a Apuração (Assessment) do resumo da venda.
        var kind = Assert.IsAssignableFrom<IEdmEnumType>(link.FindProperty("Kind").Type.Definition);
        Assert.Contains("FutureDeliveryInvoice", kind.Members.Select(m => m.Name));
        var status = Assert.IsAssignableFrom<IEdmEnumType>(link.FindProperty("Status").Type.Definition);
        Assert.Equal(["Pending", "Active", "Reversed"], status.Members.Select(m => m.Name));
        var origin = Assert.IsAssignableFrom<IEdmEnumType>(link.FindProperty("Origin").Type.Definition);
        Assert.Equal(["System", "Manual"], origin.Members.Select(m => m.Name));

        var plan = ElementOf(invoice, "Plans");
        Assert.Equal("PurchaseCoveragePlanDto", plan.Name);
        AssertProperties(plan, "Key", "PurchaseInvoiceItemKey", "PurchaseContractKey", "ContractCode", "StorageTransactionKey",
            "StorageTransactionCode", "Quantity", "Amount", "CreatedAt", "CreatedBy");
        AssertTypes(plan, ("Key", "Edm.Guid"), ("PurchaseInvoiceItemKey", "Edm.Guid"), ("PurchaseContractKey", "Edm.Guid"),
            ("StorageTransactionKey", "Edm.Guid"), ("Quantity", "Edm.Decimal"), ("Amount", "Edm.Decimal"));
    }

    [Fact]
    public void Contract_dto_exposes_the_exact_properties_and_nested_types()
    {
        var contract = Complex("PurchaseCoverageContractDto");
        AssertProperties(contract, "PurchaseContractKey", "ContractedQuantity", "DeliveredQuantity", "CoveredQuantity", "PendingQuantity",
            "BalanceQuantity", "ContractOnlyQuantity", "PricePerKg", "DeliveredAmount", "CoveredAmount", "PendingAmount", "BalanceAmount",
            "Deliveries", "Links", "FutureDelivery");
        Assert.All(new[] { "PricePerKg", "DeliveredAmount", "BalanceAmount" }, name => Assert.True(contract.FindProperty(name).Type.IsNullable, name));
        Assert.False(contract.FindProperty("CoveredAmount").Type.IsNullable);
        AssertTypes(contract, ("PurchaseContractKey", "Edm.Guid"), ("ContractedQuantity", "Edm.Decimal"), ("DeliveredQuantity", "Edm.Decimal"),
            ("CoveredQuantity", "Edm.Decimal"), ("PendingQuantity", "Edm.Decimal"), ("BalanceQuantity", "Edm.Decimal"), ("ContractOnlyQuantity", "Edm.Decimal"),
            ("PricePerKg", "Edm.Decimal"), ("DeliveredAmount", "Edm.Decimal"), ("CoveredAmount", "Edm.Decimal"), ("PendingAmount", "Edm.Decimal"),
            ("BalanceAmount", "Edm.Decimal"));

        var delivery = ElementOf(contract, "Deliveries");
        Assert.Equal("PurchaseCoverageDeliveryDto", delivery.Name);
        AssertProperties(delivery, "StorageTransactionKey", "Code", "Date", "TypeName", "AllocatedQuantity", "CoveredQuantity", "PendingQuantity",
            "BalanceQuantity", "InvoiceNumbers");
        Assert.Equal("PurchaseCoverageLinkDto", ElementOf(contract, "Links").Name);

        AssertTypes(delivery, ("StorageTransactionKey", "Edm.Guid"), ("AllocatedQuantity", "Edm.Decimal"), ("CoveredQuantity", "Edm.Decimal"),
            ("PendingQuantity", "Edm.Decimal"), ("BalanceQuantity", "Edm.Decimal"));
        AssertTypes(Complex("PurchaseCoverageContractOptionDto"), ("PurchaseContractKey", "Edm.Guid"));
        AssertProperties(Complex("PurchaseCoverageContractOptionDto"), "PurchaseContractKey", "Code", "ItemCode", "IsLineContract");
    }

    /// <summary>GAC-1226 parte B, Tarefa 6: o saldo da NF mãe, sozinho e dentro das duas visões.</summary>
    [Fact]
    public void Future_delivery_balance_has_the_declared_function_and_types()
    {
        var function = Function("PurchaseInvoicesFutureDeliveryBalance");
        Assert.False(function.IsBound);
        Assert.Equal([("Key", "Edm.Guid")], Shape(function));
        var balance = (IEdmComplexType)function.ReturnType.Definition;
        Assert.Equal("PurchaseFutureDeliveryBalance", balance.Name);
        Assert.True(function.ReturnType.IsNullable);

        AssertProperties(balance, "MotherKey", "MotherNumber", "Situation", "ClosedManually", "ClosedAt", "ClosedBy", "ClosedReason",
            "Lines", "Remittances");
        var situation = Assert.IsAssignableFrom<IEdmEnumType>(balance.FindProperty("Situation").Type.Definition);
        Assert.Equal(["NoRemittance", "InProgress", "Complete", "PendingComplement", "PendingReturn"], situation.Members.Select(m => m.Name));

        var line = ElementOf(balance, "Lines");
        AssertProperties(line, "ItemKey", "ItemCode", "InvoicedKg", "InvoicedAmount", "RemittedKg", "RemittedAmount", "BalanceKg",
            "BalanceAmount");
        AssertTypes(line, ("ItemKey", "Edm.Guid"), ("BalanceKg", "Edm.Decimal"), ("BalanceAmount", "Edm.Decimal"));

        var remittance = ElementOf(balance, "Remittances");
        AssertProperties(remittance, "Key", "Number", "IssueDate", "Status", "Kg", "Amount");
        Assert.IsAssignableFrom<IEdmEnumType>(remittance.FindProperty("Status").Type.Definition);

        var ofInvoice = Complex("PurchaseCoverageInvoiceDto").FindProperty("FutureDelivery").Type;
        Assert.True(ofInvoice.IsNullable);
        Assert.Same(balance, ofInvoice.Definition);
        Assert.Same(balance, ElementOf(Complex("PurchaseCoverageContractDto"), "FutureDelivery"));
    }

    [Fact]
    public void Write_actions_have_the_declared_parameters_and_results()
    {
        var create = Action("PurchaseCoverageCreateLink");
        Assert.False(create.IsBound);
        Assert.Equal(
            [("PurchaseInvoiceItemKey", "Edm.Guid"), ("PurchaseContractKey", "Edm.Guid"), ("StorageTransactionKey", "Edm.Guid"),
             ("Quantity", "Edm.Double"), ("Amount", "Edm.Double")],
            Shape(create));
        Assert.Equal("Edm.Guid", create.ReturnType.FullName());
        Assert.Equal(["StorageTransactionKey"], create.Parameters.Where(p => p is IEdmOptionalParameter).Select(p => p.Name));

        var planSave = Action("PurchaseCoveragePlanSave");
        Assert.Equal(Shape(create), Shape(planSave));
        Assert.Equal("Edm.Guid", planSave.ReturnType.FullName());
        Assert.Equal(["StorageTransactionKey"], planSave.Parameters.Where(p => p is IEdmOptionalParameter).Select(p => p.Name));

        var distribute = Action("PurchaseCoverageDistribute");
        Assert.Equal([("Key", "Edm.Guid"), ("StorageTransactionKeys", "Collection(Edm.Guid)"), ("Quantities", "Collection(Edm.Double)")],
            Shape(distribute));
        Assert.Null(distribute.ReturnType);

        var remove = Action("PurchaseCoveragePlanRemove");
        Assert.Equal([("Key", "Edm.Guid")], Shape(remove));
        Assert.Null(remove.ReturnType);
    }

    /// <summary>GAC-1226 parte B, Tarefa 8: ligadas ao Documento de Entrada (a chave vem na URL).</summary>
    [Theory]
    [InlineData("PurchaseInvoicesMarkAsFutureDeliveryMother", null, null)]
    [InlineData("PurchaseInvoicesCloseFutureDeliveryRemittances", "Reason", "Edm.String")]
    [InlineData("PurchaseInvoicesReopenFutureDeliveryRemittances", null, null)]
    [InlineData("PurchaseInvoicesSetFutureDeliveryMother", "MotherKey", "Edm.Guid")]
    public void Future_delivery_actions_are_bound_to_the_purchase_invoice(string name, string? parameter, string? type)
    {
        var action = Action(name);

        Assert.True(action.IsBound);
        Assert.Equal("Default", action.Namespace);
        Assert.Same(Model.EntityContainer.FindEntitySet("PurchaseInvoices")!.EntityType, action.Parameters.First().Type.Definition);
        Assert.Equal(parameter is null ? [] : [(parameter, type!)], Shape(action).Skip(1));
        Assert.Null(action.ReturnType);
    }

    [Fact]
    public void Reversal_stays_on_the_existing_fiscal_coverage_action()
    {
        Assert.DoesNotContain(Model.SchemaElements.OfType<IEdmAction>(), a => a.Name.StartsWith("PurchaseCoverageReverse", StringComparison.Ordinal));
        Assert.Equal([("Key", "Edm.Guid"), ("Reason", "Edm.String")], Shape(Action("FiscalCoverageReverseLink")));
    }
}
