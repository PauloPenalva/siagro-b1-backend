using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Web.Extensions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 Task 12: o "Informar Nota Fiscal" existe nos dois modos; só o registro no ERP muda — nada no STANDALONE,
/// nota de crédito de sequência externa no SAPB1 (que também precisa do "Transmitir" pela classe concreta, o núcleo da
/// efetivação).
/// </summary>
public class SalesReturnTaxDocumentRegistrationTests
{
    private static Type? Last<T>(IServiceCollection services) =>
        services.Last(d => d.ServiceType == typeof(T)).ImplementationType;

    [Fact]
    public void Standalone_informs_without_erp()
    {
        var services = new ServiceCollection().AddStandAloneServices().AddApplicationServices();

        Assert.Equal(typeof(NullSalesReturnErpTaxDocument), Last<ISalesReturnErpTaxDocument>(services));
        Assert.Contains(services, d => d.ServiceType == typeof(SalesReturnInformTaxDocumentService));
    }

    [Fact]
    public void Sapb1_books_the_customer_note_in_sap()
    {
        var services = new ServiceCollection().AddSapServices().AddSapSalesReturnTaxDocument().AddApplicationServices();

        // Classe concreta (RegisterNewAsync/CompensateNewAsync da devolução do cliente) e a interface, pela fábrica, na mesma instância do escopo.
        Assert.Equal(typeof(SapSalesReturnTaxDocumentService), Last<SapSalesReturnTaxDocumentService>(services));
        Assert.Contains(services, d => d.ServiceType == typeof(ISalesReturnErpTaxDocument) && d.ImplementationFactory is not null);
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(NullSalesReturnErpTaxDocument));
        // A controller do "Informar"/"Remover" resolve o serviço também em SAPB1.
        Assert.Contains(services, d => d.ServiceType == typeof(SalesReturnInformTaxDocumentService));
        Assert.Contains(services, d => d.ServiceType == typeof(SapSalesInvoiceIssueService));
        Assert.Contains(services, d => d.ServiceType == typeof(ISalesInvoiceNfeIssuer) && d.ImplementationFactory is not null);
    }
}
