using Flurl.Http.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// P8 (GAC-1226 fatia 3): o tempo esgotado do <c>HttpClient</c> da Service Layer nunca chega a quem chama como
/// <see cref="OperationCanceledException"/> — que a sincronização e o "Atualizar situação" deixam passar para não engolir
/// cancelamento de verdade. O Flurl converte o cancelamento do próprio tempo em <c>FlurlHttpTimeoutException</c> (uma
/// <c>FlurlHttpException</c> sem status), e o cliente a traduz: leitura → "sem resposta" com a marca de indisponível;
/// gravação → resultado desconhecido. Sem rede: o <see cref="HttpTest"/> simula o login e o tempo esgotado.
/// </summary>
public class B1SLayerServiceLayerClientTimeoutTests
{
    private const string Url = "https://sl.siagro.test:50000/b1s/v1";

    private static B1SLayerServiceLayerClient Client() =>
        new(new SapServiceLayerOptions(Url, "SBO_TEST", "manager", "x", false, "SBO_TEST"),
            NullLogger<B1SLayerServiceLayerClient>.Instance);

    private static HttpTest LoginThenTimeout()
    {
        var http = new HttpTest();
        http.ForCallsTo("*/Login").RespondWithJson(new { SessionId = "s", Version = "1000000", SessionTimeout = 30 });
        http.SimulateTimeout();
        return http;
    }

    [Fact]
    public async Task Read_timeout_is_no_response_marked_unavailable_never_a_cancellation()
    {
        using var http = LoginThenTimeout();

        var e = await Record.ExceptionAsync(() =>
            Client().FindDocumentByReferenceAsync(SapMarketingDocument.PurchaseInvoice, "ABC123", "F0001"));

        Assert.IsNotAssignableFrom<OperationCanceledException>(e);
        var refusal = Assert.IsType<DefaultException>(e);
        Assert.StartsWith(SapServiceLayerError.NoResponseMessage, refusal.Message);
        Assert.Equal(SapServiceLayerUnavailability.NoResponse, SapServiceLayerError.UnavailabilityOf(refusal));
        Assert.True(SapServiceLayerError.StopsTheRound(refusal));
    }

    [Fact]
    public async Task Draft_state_read_timeout_is_no_response_too()
    {
        using var http = LoginThenTimeout();

        var e = await Record.ExceptionAsync(() => Client().GetDraftStateAsync(131430));

        Assert.IsNotAssignableFrom<OperationCanceledException>(e);
        Assert.Equal(SapServiceLayerUnavailability.NoResponse, SapServiceLayerError.UnavailabilityOf(e!));
    }

    [Fact]
    public async Task Write_timeout_is_an_unknown_result_never_a_cancellation()
    {
        using var http = LoginThenTimeout();

        var e = await Record.ExceptionAsync(() => Client().CancelDocumentAsync(SapMarketingDocument.PurchaseInvoice, 139120));

        Assert.IsNotAssignableFrom<OperationCanceledException>(e);
        Assert.IsType<SapResultUnknownException>(e);
        Assert.True(SapServiceLayerError.StopsTheRound(e!));
    }
}
