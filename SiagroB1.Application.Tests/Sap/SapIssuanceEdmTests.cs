using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>O EDM real para a emissão de documentos pelo SAP (GAC-1226 Parte B): as telas chamam pelo nome e pelos parâmetros.</summary>
public class SapIssuanceEdmTests
{
    private static IEdmModel Model()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();

        return builder.GetEdmModel();
    }

    [Fact]
    public void NfeIssuanceIsActive_is_a_function_taking_the_branch_and_returning_boolean()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "NfeIssuanceIsActive");

        Assert.Equal("Edm.String", function.Parameters.Single(p => p.Name == "BranchCode").Type.FullName());
        Assert.Equal("Edm.Boolean", function.ReturnType.FullName());
    }

    [Fact]
    public void SapNfSequences_is_a_parameterless_function_returning_a_collection_of_options()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "SapNfSequences");

        Assert.Empty(function.Parameters);
        Assert.True(function.ReturnType.IsCollection());
    }

    [Fact]
    public void SapWarehouses_is_a_function_taking_the_branch_and_returning_a_collection_of_options()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "SapWarehouses");

        Assert.Equal("Edm.String", function.Parameters.Single(p => p.Name == "BranchCode").Type.FullName());
        Assert.True(function.ReturnType.IsCollection());
    }

    [Fact]
    public void PaymentConditionOptions_is_a_parameterless_function_returning_a_collection_of_options()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "PaymentConditionOptions");

        Assert.Empty(function.Parameters);
        Assert.True(function.ReturnType.IsCollection());
    }
}
