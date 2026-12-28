using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.FiscalCoverage;

/// <summary>
/// O EDM real do serviço para as leituras da cobertura fiscal (GAC-1226 §6 e §9): as telas de carga, contrato e documento
/// chamam as functions pelo nome, com <c>Key</c> Guid, e leem o resumo como tipo complexo.
/// </summary>
public class FiscalCoverageEdmTests
{
    private static readonly IEdmModel Model = Build();

    private static IEdmModel Build()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();
        return builder.GetEdmModel();
    }

    private static IEdmFunction Function(string name) =>
        Model.SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == name);

    [Theory]
    [InlineData("FiscalCoverageForLoad")]
    [InlineData("FiscalCoverageForContract")]
    [InlineData("FiscalCoverageForInvoice")]
    public void Summary_functions_take_the_key_and_return_the_summary(string name)
    {
        var function = Function(name);

        Assert.False(function.IsBound);
        var parameter = Assert.Single(function.Parameters);
        Assert.Equal(("Key", "Edm.Guid"), (parameter.Name, parameter.Type.FullName()));
        var type = Assert.IsAssignableFrom<IEdmComplexType>(function.ReturnType.Definition);
        Assert.Equal("FiscalCoverageSummaryDto", type.Name);
    }

    [Fact]
    public void Summary_exposes_every_field_with_the_assessment_as_enum()
    {
        var type = (IEdmComplexType)Function("FiscalCoverageForLoad").ReturnType.Definition;
        var names = type.StructuralProperties().Select(p => p.Name).ToList();

        Assert.Equal(
            new[]
            {
                "AccountingAdjustmentAmount", "AccountingAdjustmentQuantity",
                "AdjustmentAmount", "AdjustmentKind", "AdjustmentQuantity", "Assessment", "AuthorizedCount", "BalanceAmount", "BalanceQuantity", "CheckedQuantity", "Deliveries",
                "DischargedQuantity", "Enabled", "FiscalAmount", "FiscalQuantity", "HasOlderDeliveries", "InvoiceExcessQuantity",
                "InvoicedAmount", "InvoicedQuantity", "IsAdjustment", "IssuedByCustomer", "LineBalances", "Links", "MissingPrice", "PendingCount", "RealAmount", "RealQuantity",
                "ShippedQuantity", "StartDate", "UnassessedAmount", "UnassessedCount", "UnassessedQuantity", "UnitWarning",
                "WithinTolerance",
            },
            names.OrderBy(n => n, StringComparer.Ordinal));

        var assessment = Assert.IsAssignableFrom<IEdmEnumType>(type.FindProperty("Assessment").Type.Definition);
        Assert.Equal(["None", "Provisional", "Final"], assessment.Members.Select(m => m.Name));

        var deliveries = type.FindProperty("Deliveries").Type;
        Assert.True(deliveries.IsCollection());
        var delivery = (IEdmComplexType)deliveries.AsCollection().ElementType().Definition;
        Assert.IsAssignableFrom<IEdmEnumType>(delivery.FindProperty("Assessment").Type.Definition);
        Assert.NotNull(delivery.FindProperty("RealAmount"));
        Assert.Equal(
            ["AccountingAdjustmentAmount", "AccountingAdjustmentQuantity", "AdjustmentAmount", "AdjustmentQuantity", "Assessment", "BalanceAmount",
             "BalanceQuantity", "ContractCode", "DeliveryItemKey", "FiscalAmount", "FiscalQuantity", "InvoiceNumber", "LoadCode", "RealAmount",
             "RealQuantity", "RestorableAmount", "RestorableQuantity", "RestoresReversedLink", "SalesContractKey", "SalesInvoiceKey",
             "ShipmentLoadKey", "TaxDocumentNumber"],
            delivery.StructuralProperties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));

        var links = type.FindProperty("Links").Type;
        Assert.True(links.IsCollection());
        var link = (IEdmComplexType)links.AsCollection().ElementType().Definition;
        Assert.Equal("Edm.String", link.FindProperty("Status").Type.FullName());
        Assert.NotNull(link.FindProperty("AccessKey"));
        Assert.Equal(
            ["AccessKey", "AccountingReference", "AdjustmentReason", "Amount", "ContractCode", "CreatedAt", "CreatedBy", "DeliveryItemKey",
             "InvoiceNumber", "IsAdjustment", "Key", "Kind", "LoadCode", "NfeStatus", "Origin", "Quantity", "ReversalReason", "ReversedAt",
             "ReversedBy", "SalesContractKey", "SalesInvoiceItemKey", "SalesInvoiceKey", "ShipmentLoadKey", "Status", "TaxDocumentNumber"],
            link.StructuralProperties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void Options_function_has_no_parameter_and_returns_the_flags()
    {
        var function = Function("FiscalCoverageOptions");

        Assert.Empty(function.Parameters);
        var type = Assert.IsAssignableFrom<IEdmComplexType>(function.ReturnType.Definition);
        Assert.Equal(["AdjustmentsEnabled", "AdvanceBillingEnabled", "CanManage", "CanManageAdjustments", "Enabled", "FutureDeliveryMotherUsageCode",
             "FutureDeliveryRemittanceUsageCode", "PurchaseEnabled", "StartDate"],
            type.StructuralProperties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }
    [Fact]
    public void Manual_link_actions_and_linkable_deliveries_are_in_the_model()
    {
        var reverse = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalCoverageReverseLink");
        Assert.Equal([("Key", "Edm.Guid"), ("Reason", "Edm.String")],
            reverse.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.True(reverse.Parameters.Single(p => p.Name == "Reason").Type.IsNullable);

        var verifyKey = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalCoverageVerifyKey");
        Assert.Equal([("Key", "Edm.Guid")], verifyKey.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Equal("Edm.String", verifyKey.ReturnType.FullName());

        var create = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalCoverageCreateLink");
        Assert.Equal(
            [("SalesInvoiceItemKey", "Edm.Guid"), ("DeliveryItemKey", "Edm.Guid"), ("SalesContractKey", "Edm.Guid"),
             ("Quantity", "Edm.Double"), ("Amount", "Edm.Double")],
            create.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Equal("Edm.Guid", create.ReturnType.FullName());

        var linkable = Function("FiscalCoverageLinkableDeliveries");
        Assert.Equal(("Key", "Edm.Guid"), (linkable.Parameters.Single().Name, linkable.Parameters.Single().Type.FullName()));
        Assert.True(linkable.ReturnType.IsCollection());
        Assert.Equal("FiscalCoverageDeliveryDto", ((IEdmComplexType)linkable.ReturnType.AsCollection().ElementType().Definition).Name);

        var summary = (IEdmComplexType)Function("FiscalCoverageForInvoice").ReturnType.Definition;
        var line = (IEdmComplexType)summary.FindProperty("LineBalances").Type.AsCollection().ElementType().Definition;
        Assert.Equal(["ItemCode", "ItemName", "LineAmount", "LineQuantity", "LinkedAmount", "LinkedQuantity", "RemainingAmount", "RemainingQuantity", "SalesInvoiceItemKey", "ValueOnly"],
            line.StructuralProperties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void Adjustment_actions_declare_parameters_with_double_amounts_and_collections()
    {
        var create = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalAdjustmentsCreate");
        Assert.False(create.IsBound);
        Assert.Equal(
            [("Type", "Edm.String"), ("OriginInvoiceKey", "Edm.Guid"), ("OriginItemKey", "Edm.Guid"), ("UsageCode", "Edm.Int32"),
             ("Quantity", "Edm.Double"), ("Amount", "Edm.Double"), ("PaymentConditionCode", "Edm.Int32"), ("TaxPayerComments", "Edm.String"),
             ("ShipmentLoadKey", "Edm.Guid"), ("DeliveryItemKeys", "Collection(Edm.Guid)"), ("SalesContractKeys", "Collection(Edm.Guid)"),
             ("Quantities", "Collection(Edm.Double)"), ("Amounts", "Collection(Edm.Double)")],
            create.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Equal("Edm.Guid", create.ReturnType.FullName());

        var allocate = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalAdjustmentsAllocate");
        Assert.Equal(
            [("Key", "Edm.Guid"), ("DeliveryItemKeys", "Collection(Edm.Guid)"), ("SalesContractKeys", "Collection(Edm.Guid)"),
             ("Quantities", "Collection(Edm.Double)"), ("Amounts", "Collection(Edm.Double)")],
            allocate.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Null(allocate.ReturnType);
    }

    [Fact]
    public void Adjustment_list_and_search_are_actions_returning_collections_of_complex_types()
    {
        var list = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalAdjustmentsList");
        Assert.Equal(
            [("CardCode", "Edm.String"), ("SalesContractKey", "Edm.Guid"), ("CustomerContractNumber", "Edm.String"), ("Status", "Edm.String"),
             ("OnlyUnallocated", "Edm.Boolean"), ("DateFrom", "Edm.String"), ("DateTo", "Edm.String")],
            list.Parameters.Select(p => (p.Name, p.Type.FullName())));
        var row = (IEdmComplexType)list.ReturnType.AsCollection().ElementType().Definition;
        Assert.Equal("FiscalAdjustmentRowDto", row.Name);
        Assert.Equal(
            ["Amount", "CardCode", "CardName", "InvoiceDate", "InvoiceNumber", "InvoiceStatus", "IssuedByCustomer", "Key", "LoadCode", "NfeStatus",
             "OriginInvoiceNumber", "OriginTaxDocumentNumber", "Quantity", "RemainingAmount", "RemainingQuantity", "TaxDocumentNumber", "Type", "ValueOnly"],
            row.StructuralProperties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));

        var search = Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "FiscalAdjustmentsSearchDeliveries");
        Assert.Equal(
            [("Key", "Edm.Guid"), ("OriginItemKey", "Edm.Guid"), ("SalesContractKey", "Edm.Guid"), ("CustomerContractNumber", "Edm.String"),
             ("InvoiceNumber", "Edm.String"), ("TaxDocumentNumber", "Edm.String"), ("LoadCode", "Edm.String"),
             ("CardCode", "Edm.String"), ("ItemCode", "Edm.String"), ("OnlyFinalWithBalance", "Edm.Boolean")],
            search.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Equal("FiscalCoverageDeliveryDto",
            ((IEdmComplexType)search.ReturnType.AsCollection().ElementType().Definition).Name);
    }

    [Fact]
    public void Adjustment_actions_declare_optional_only_what_the_controller_tolerates_absent()
    {
        static (string Name, bool Optional)[] Shape(IEdmAction a) =>
            a.Parameters.Select(p => (p.Name, p is IEdmOptionalParameter)).ToArray();
        IEdmAction Action(string name) => Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == name);

        // Obrigatórios: tipo e NF citada. O resto, ausente = padrão (kg/R$ 0, sem rateio, sem carga...).
        Assert.Equal(
            [("Type", false), ("OriginInvoiceKey", false), ("OriginItemKey", true), ("UsageCode", true), ("Quantity", true),
             ("Amount", true), ("PaymentConditionCode", true), ("TaxPayerComments", true), ("ShipmentLoadKey", true),
             ("DeliveryItemKeys", true), ("SalesContractKeys", true), ("Quantities", true), ("Amounts", true)],
            Shape(Action("FiscalAdjustmentsCreate")));

        // Ratear sem entrega não faz sentido: o documento e as quatro listas são obrigatórios.
        Assert.Equal(
            [("Key", false), ("DeliveryItemKeys", false), ("SalesContractKeys", false), ("Quantities", false), ("Amounts", false)],
            Shape(Action("FiscalAdjustmentsAllocate")));

        Assert.All(Shape(Action("FiscalAdjustmentsList")), p => Assert.True(p.Optional, p.Name));
        Assert.All(Shape(Action("FiscalAdjustmentsSearchDeliveries")), p => Assert.True(p.Optional, p.Name));
    }

    [Fact]
    public void Customer_return_and_accounting_adjustment_actions_declare_signed_double_amounts_all_optional()
    {
        IEdmAction Action(string name) => Model.SchemaElements.OfType<IEdmAction>().Single(a => a.Name == name);

        var register = Action("FiscalAdjustmentsRegisterCustomerReturn");
        Assert.False(register.IsBound);
        Assert.Equal(
            [("CardCode", "Edm.String"), ("BranchCode", "Edm.String"), ("AccessKey", "Edm.String"), ("Number", "Edm.String"),
             ("Series", "Edm.String"), ("IssueDate", "Edm.String"), ("OriginInvoiceKey", "Edm.Guid"), ("OriginItemKey", "Edm.Guid"),
             ("ItemCode", "Edm.String"), ("UsageCode", "Edm.Int32"), ("Quantity", "Edm.Double"), ("Amount", "Edm.Double"),
             ("TaxPayerComments", "Edm.String"), ("DeliveryItemKeys", "Collection(Edm.Guid)"), ("SalesContractKeys", "Collection(Edm.Guid)"),
             ("Quantities", "Collection(Edm.Double)"), ("Amounts", "Collection(Edm.Double)")],
            register.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Equal("Edm.Guid", register.ReturnType.FullName());
        // O controller devolve a mensagem do serviço para o que falta: nada pode ser recusado antes pelo leitor de parâmetros.
        Assert.All(register.Parameters, p => Assert.True(p is IEdmOptionalParameter, p.Name));

        var accounting = Action("FiscalAccountingAdjustmentsCreate");
        Assert.False(accounting.IsBound);
        Assert.Equal(
            [("DeliveryItemKey", "Edm.Guid"), ("SalesContractKey", "Edm.Guid"), ("Quantity", "Edm.Double"), ("Amount", "Edm.Double"),
             ("Reason", "Edm.String"), ("AccountingReference", "Edm.String")],
            accounting.Parameters.Select(p => (p.Name, p.Type.FullName())));
        Assert.Equal("Edm.Guid", accounting.ReturnType.FullName());
        Assert.All(accounting.Parameters, p => Assert.True(p is IEdmOptionalParameter, p.Name));
    }
}
