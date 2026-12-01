using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.Nfe;

/// <summary>Modelo EDM do "Informar Nota Fiscal" da devolução (GAC-1226 §6.4).</summary>
public class SalesReturnInformTaxDocumentEdmTests
{
    private static IEdmModel Model()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();
        return builder.GetEdmModel();
    }

    [Fact]
    public void Inform_action_takes_key_number_series_access_key_and_issue_date()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "SalesReturnsInformTaxDocument");

        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "Key").Type.FullName());
        Assert.Equal("Edm.String", action.Parameters.Single(p => p.Name == "Number").Type.FullName());
        Assert.Equal("Edm.String", action.Parameters.Single(p => p.Name == "Series").Type.FullName());
        Assert.Equal("Edm.String", action.Parameters.Single(p => p.Name == "AccessKey").Type.FullName());
        Assert.Equal("Edm.DateTimeOffset", action.Parameters.Single(p => p.Name == "IssueDate").Type.FullName());
    }

    [Fact]
    public void Remove_action_takes_the_key()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "SalesReturnsRemoveTaxDocument");

        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "Key").Type.FullName());
    }

    [Fact]
    public void Sales_invoice_exposes_the_informed_note_fields()
    {
        var type = Model().SchemaElements.OfType<IEdmEntityType>().Single(t => t.Name == "SalesInvoice");

        Assert.NotNull(type.FindProperty("TaxDocumentIssuedByThirdParty"));
        Assert.NotNull(type.FindProperty("TaxDocumentIssueDate"));
    }
}
