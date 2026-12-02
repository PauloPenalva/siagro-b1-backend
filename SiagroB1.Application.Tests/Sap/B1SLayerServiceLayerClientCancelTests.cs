using System.Net.Http;
using Flurl.Http.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Revisão final BE-T4: o cancelamento da nota de entrada pela Service Layer com a resposta -5002 ("documento fechado").
/// -5002 é um código genérico: só vale como "já cancelada" se a releitura disser <c>Cancelled = tYES</c>; com a nota viva
/// (<c>tNO</c>, fechada por outro motivo) a recusa do SAP sobe. Sem rede: o <see cref="HttpTest"/> simula o SAP.
/// </summary>
public class B1SLayerServiceLayerClientCancelTests
{
    private const string Url = "https://sl.siagro.test:50000/b1s/v1";
    private const int DocEntry = 139120;

    private static B1SLayerServiceLayerClient Client() =>
        new(new SapServiceLayerOptions(Url, "SBO_TEST", "manager", "x", false, "SBO_TEST"),
            NullLogger<B1SLayerServiceLayerClient>.Instance);

    private static HttpTest AlreadyClosedThenReread(string cancelled)
    {
        var http = new HttpTest();
        http.ForCallsTo("*/Login").RespondWithJson(new { SessionId = "s", Version = "1000000", SessionTimeout = 30 });
        http.ForCallsTo($"*/PurchaseInvoices({DocEntry})/Cancel").WithVerb(HttpMethod.Post).RespondWithJson(
            new { error = new { code = -5002, message = new { lang = "pt-br", value = "Documento já fechado" } } }, 400);
        http.ForCallsTo($"*/PurchaseInvoices({DocEntry})*").WithVerb(HttpMethod.Get)
            .RespondWithJson(new { DocEntry, Cancelled = cancelled });
        return http;
    }

    [Fact]
    public async Task Already_closed_answer_with_the_note_reread_as_cancelled_is_success()
    {
        using var http = AlreadyClosedThenReread("tYES");

        await Client().CancelDocumentAsync(SapMarketingDocument.PurchaseInvoice, DocEntry);

        http.ShouldHaveCalled($"*/PurchaseInvoices({DocEntry})*").WithVerb(HttpMethod.Get);
    }

    [Fact]
    public async Task Already_closed_answer_with_the_note_still_alive_rethrows_the_sap_refusal()
    {
        using var http = AlreadyClosedThenReread("tNO");

        var e = await Record.ExceptionAsync(() => Client().CancelDocumentAsync(SapMarketingDocument.PurchaseInvoice, DocEntry));

        var refusal = Assert.IsType<DefaultException>(e);
        Assert.Contains("Documento já fechado", refusal.Message);
    }
}
