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
                "AdjustmentAmount", "AdjustmentKind", "AdjustmentQuantity", "Assessment", "AuthorizedCount", "BalanceAmount", "BalanceQuantity", "CheckedQuantity", "Deliveries",
                "DischargedQuantity", "Enabled", "FiscalAmount", "FiscalQuantity", "HasOlderDeliveries", "InvoiceExcessQuantity",
                "InvoicedAmount", "InvoicedQuantity", "IsAdjustment", "LineBalances", "Links", "MissingPrice", "PendingCount", "RealAmount", "RealQuantity",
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

        var links = type.FindProperty("Links").Type;
        Assert.True(links.IsCollection());
        var link = (IEdmComplexType)links.AsCollection().ElementType().Definition;
        Assert.Equal("Edm.String", link.FindProperty("Status").Type.FullName());
        Assert.NotNull(link.FindProperty("AccessKey"));
    }

    [Fact]
    public void Options_function_has_no_parameter_and_returns_the_flags()
    {
        var function = Function("FiscalCoverageOptions");

        Assert.Empty(function.Parameters);
        var type = Assert.IsAssignableFrom<IEdmComplexType>(function.ReturnType.Definition);
        Assert.Equal(["AdjustmentsEnabled", "AdvanceBillingEnabled", "CanManage", "CanManageAdjustments", "Enabled", "StartDate"],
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
}
