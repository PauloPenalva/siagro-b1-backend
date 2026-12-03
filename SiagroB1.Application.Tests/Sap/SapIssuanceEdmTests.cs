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

    [Fact]
    public void SalesInvoicesIssueNfe_takes_the_key_and_an_optional_series()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "SalesInvoicesIssueNfe");

        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "Key").Type.FullName());
        Assert.IsNotAssignableFrom<IEdmOptionalParameter>(action.Parameters.Single(p => p.Name == "Key"));
        var series = action.Parameters.Single(p => p.Name == "Series");
        Assert.Equal("Edm.Int32", series.Type.FullName());
        Assert.IsAssignableFrom<IEdmOptionalParameter>(series);
    }

    [Fact]
    public void SalesInvoicesRefreshSapStatus_takes_the_key_and_returns_the_nfe_outcome()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "SalesInvoicesRefreshSapStatus");

        var key = Assert.Single(action.Parameters);
        Assert.Equal("Key", key.Name);
        Assert.Equal("Edm.Guid", key.Type.FullName());
        Assert.EndsWith("NfeIssueOutcomeDto", action.ReturnType.FullName());
        Assert.False(action.IsBound);
    }

    [Fact]
    public void SalesInvoicesSapLastError_is_a_function_taking_the_key_and_returning_string()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "SalesInvoicesSapLastError");

        Assert.Equal("Edm.Guid", function.Parameters.Single().Type.FullName());
        Assert.Equal("Key", function.Parameters.Single().Name);
        Assert.Equal("Edm.String", function.ReturnType.FullName());
        Assert.False(function.IsBound);
    }

    [Fact]
    public void SapNfSequencesOfBranch_is_a_function_taking_the_branch_and_returning_a_collection_of_options()
    {
        // A função sem parâmetro continua (a tela implantada a chama); a da filial é uma função a mais.
        var functions = Model().SchemaElements.OfType<IEdmFunction>().ToList();
        Assert.Single(functions, f => f.Name == "SapNfSequences");
        var function = functions.Single(f => f.Name == "SapNfSequencesOfBranch");

        Assert.Equal("Edm.String", function.Parameters.Single(p => p.Name == "BranchCode").Type.FullName());
        Assert.True(function.ReturnType.IsCollection());
    }

    [Fact]
    public void SalesInvoicesSapDanfe_is_a_function_taking_the_invoice_key()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "SalesInvoicesSapDanfe");

        Assert.Equal("Edm.Guid", function.Parameters.Single(p => p.Name == "Key").Type.FullName());
        Assert.False(function.IsBound);
    }

    [Fact]
    public void PurchaseInvoicesSapDanfe_is_a_function_taking_the_invoice_key()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "PurchaseInvoicesSapDanfe");

        Assert.Equal("Edm.Guid", function.Parameters.Single(p => p.Name == "Key").Type.FullName());
        Assert.False(function.IsBound);
    }

    [Fact]
    public void SapSupplierGroups_and_SapWithholdingCodes_are_parameterless_functions_returning_collections()
    {
        foreach (var name in new[] { "SapSupplierGroups", "SapWithholdingCodes" })
        {
            var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == name);

            Assert.Empty(function.Parameters);
            Assert.True(function.ReturnType.IsCollection());
        }
    }
}
