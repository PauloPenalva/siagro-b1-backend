using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>O EDM real para o Documento de Entrada em SAPB1 (GAC-1226 fatia 3): a tela chama pelo nome e pelos parâmetros.</summary>
public class PurchaseInvoiceSapEdmTests
{
    private static IEdmModel Model()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();
        return builder.GetEdmModel();
    }

    [Fact]
    public void PurchaseInvoicesRefreshSapStatus_takes_the_key_and_returns_the_status_dto()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "PurchaseInvoicesRefreshSapStatus");

        var key = Assert.Single(action.Parameters);
        Assert.Equal("Key", key.Name);
        Assert.Equal("Edm.Guid", key.Type.FullName());
        Assert.EndsWith("PurchaseInvoiceSapStatusDto", action.ReturnType.FullName());
        Assert.False(action.IsBound);
    }

    [Fact]
    public void PurchaseInvoiceSapStatusDto_is_a_complex_type_with_the_four_fields()
    {
        var type = Model().SchemaElements.OfType<IEdmComplexType>().Single(t => t.Name == "PurchaseInvoiceSapStatusDto");

        Assert.Equal(new[] { "InvoiceStatus", "SapDocEntry", "SapDocNum", "SapPendingReason" },
            type.DeclaredProperties.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void PurchaseInvoicesSapLastError_is_a_function_taking_the_key_and_returning_string()
    {
        var function = Model().SchemaElements.OfType<IEdmFunction>().Single(f => f.Name == "PurchaseInvoicesSapLastError");

        Assert.Equal("Key", function.Parameters.Single().Name);
        Assert.Equal("Edm.Guid", function.Parameters.Single().Type.FullName());
        Assert.Equal("Edm.String", function.ReturnType.FullName());
        Assert.False(function.IsBound);
    }

    [Fact]
    public void The_sap_fields_of_the_document_and_of_the_line_are_plain_properties()
    {
        var model = Model();
        var invoice = model.SchemaElements.OfType<IEdmEntityType>().Single(t => t.Name == "PurchaseInvoice");
        var item = model.SchemaElements.OfType<IEdmEntityType>().Single(t => t.Name == "PurchaseInvoiceItem");

        foreach (var name in new[] { "SapDraftEntry", "SapDocEntry", "SapDocNum", "SapPendingReason", "SapPendingAt" })
            Assert.IsAssignableFrom<IEdmStructuralProperty>(invoice.FindProperty(name));
        Assert.IsAssignableFrom<IEdmStructuralProperty>(item.FindProperty("SapTaxCode"));
    }

    [Fact]
    public void The_counter_note_sap_settings_are_exposed()
    {
        var model = Model();
        var invoice = model.SchemaElements.OfType<IEdmEntityType>().Single(t => t.Name == "PurchaseInvoice");
        var branch = model.SchemaElements.OfType<IEdmEntityType>().Single(t => t.Name == "Branch");

        Assert.IsAssignableFrom<IEdmStructuralProperty>(invoice.FindProperty("SapWithholdingCodes"));
        Assert.IsAssignableFrom<IEdmStructuralProperty>(invoice.FindProperty("SapWithheldAmount"));
        Assert.IsAssignableFrom<IEdmStructuralProperty>(branch.FindProperty("IssuesProducerCounterNote"));
    }

    /// <summary>Fatia 5 (Task 6): em SAPB1 a tela não manda ItemNumbers no "Devolver"; obrigatório, a ação chegaria nula.</summary>
    [Fact]
    public void Create_nfe_return_item_numbers_is_optional()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "PurchaseInvoicesCreateNfeReturn");

        Assert.IsAssignableFrom<IEdmOptionalParameter>(action.FindParameter("ItemNumbers"));
        foreach (var name in new[] { "Key", "OriginItemKeys", "Quantities", "Reason" })
            Assert.IsNotAssignableFrom<IEdmOptionalParameter>(action.FindParameter(name));
    }
}
