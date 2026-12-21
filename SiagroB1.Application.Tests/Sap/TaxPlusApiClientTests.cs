using System.Net;
using System.Text;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Cliente da API do TaxPlus (GAC-1226) contra respostas reais capturadas (fixtures). Nenhum teste
/// fala com a rede: um <see cref="HttpMessageHandler"/> falso registra a requisição.
/// </summary>
public class TaxPlusApiClientTests
{
    private const string Token = "tok-secreto-123";

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sap", "Fixtures", "TaxPlus", name), Encoding.UTF8);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (TaxPlusApiClient Client, FakeHandler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var options = new TaxPlusApiOptions("http://taxplus.local:5000/", Token, "SBO_X");
        return (new TaxPlusApiClient(new HttpClient(handler), options), handler);
    }

    private static (TaxPlusApiClient Client, FakeHandler Handler) CreateJson(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Create(_ => Json(json, status));

    [Fact]
    public async Task GetDocument_authorized_maps_fields_and_history()
    {
        var (client, handler) = CreateJson(Fixture("consultar-authorized.json"));

        var doc = await client.GetDocumentAsync("9313310027");

        Assert.NotNull(doc);
        Assert.Equal(4, doc.StatusId);
        Assert.Equal(310027, doc.DocEntry);
        Assert.Equal("35261111735975000265550010001982361835483678", doc.AccessKey);
        Assert.Equal("198236", doc.Number);
        Assert.Equal("1", doc.Series);
        Assert.Equal("C004587", doc.CardCode);

        var authorization = Assert.Single(doc.History, h => h.StatusId == 4 && h.Protocol != null);
        Assert.Equal("135260011017951", authorization.Protocol);
        Assert.Equal(new DateTime(2026, 11, 27, 21, 35, 0), authorization.ReturnedAt);
        Assert.Contains("Cód. 100", authorization.Text);

        var withoutReturn = doc.History.First(h => h.StatusId == 31);
        Assert.Null(withoutReturn.ReturnedAt);
        Assert.NotNull(withoutReturn.AddedAt);

        Assert.Equal(HttpMethod.Get, handler.Request!.Method);
        Assert.Equal(
            "http://taxplus.local:5000/api/v3/SBO_X/invent/docs/consultar?batchId=9313310027&modelo=55",
            handler.Request.RequestUri!.ToString());
        Assert.Equal(Token, handler.Request.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task GetDocument_cancelled_keeps_status_and_history_order()
    {
        var (client, _) = CreateJson(Fixture("consultar-cancelled.json"));

        var doc = await client.GetDocumentAsync("9313310028");

        Assert.NotNull(doc);
        Assert.Equal(10, doc.StatusId);
        Assert.Equal(31, doc.History[0].StatusId);
    }

    [Fact]
    public async Task GetDocument_empty_returns_null()
    {
        var (client, _) = CreateJson(Fixture("consultar-empty.json"));

        Assert.Null(await client.GetDocumentAsync("9313319999"));
    }

    [Fact]
    public async Task GetDocumentByKey_calls_consultar_with_the_key()
    {
        var (client, handler) = CreateJson(Fixture("consultar-authorized.json"));
        const string key = "35261111735975000265550010001982361835483678";

        var doc = await client.GetDocumentByKeyAsync(key);

        Assert.NotNull(doc);
        Assert.Equal(4, doc.StatusId);
        Assert.Equal(key, doc.AccessKey);
        Assert.Equal(HttpMethod.Get, handler.Request!.Method);
        Assert.Equal(
            $"http://taxplus.local:5000/api/v3/SBO_X/invent/docs/consultar?chave={key}&modelo=55",
            handler.Request.RequestUri!.ToString());
        Assert.Equal(Token, handler.Request.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task GetDocumentByKey_maps_the_note_value_and_the_issuer_tax_id()
    {
        // Resposta real (homologação, 27/11/2026): "valorDocumento":"250,000000", "cNPJ":"11.735.975/0002-65".
        var (client, _) = CreateJson(Fixture("consultar-authorized.json"));

        var doc = await client.GetDocumentByKeyAsync("35261111735975000265550010001982361835483678");

        Assert.NotNull(doc);
        Assert.Equal(250m, doc.DocumentTotal);
        Assert.Equal("11735975000265", doc.IssuerTaxId);
    }

    /// <summary>
    /// Rodada 2 (M6): a resposta real traz "250,000000" (vírgula). Um único separador seguido de 1 a 6 dígitos no fim é o
    /// decimal, seja vírgula ou ponto; com os dois, o último é o decimal e o outro é milhar.
    /// </summary>
    [Theory]
    [InlineData("250,000000", "250")]
    [InlineData("250.000000", "250")]
    [InlineData("80725,40", "80725.40")]
    [InlineData("80.725,400000", "80725.4")]
    [InlineData("80,725.40", "80725.40")]
    [InlineData("1.234.567", "1234567")]
    [InlineData("250", "250")]
    public async Task GetDocumentByKey_reads_the_note_value_with_comma_or_dot(string raw, string expected)
    {
        var json = Fixture("consultar-authorized.json")
            .Replace("\"valorDocumento\":\"250,000000\"", $"\"valorDocumento\":\"{raw}\"");
        var (client, _) = CreateJson(json);

        var doc = await client.GetDocumentByKeyAsync("35261111735975000265550010001982361835483678");

        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), doc!.DocumentTotal);
    }

    [Fact]
    public async Task GetDocumentByKey_returns_null_for_an_empty_list()
    {
        var (client, _) = CreateJson(Fixture("consultar-empty.json"));

        Assert.Null(await client.GetDocumentByKeyAsync("35261111735975000265550010001982361835483678"));
    }

    [Fact]
    public async Task GetIssuers_maps_digits_only_tax_id()
    {
        var (client, handler) = CreateJson(Fixture("entidadesemissoras.json"));

        var issuers = await client.GetIssuersAsync();

        Assert.Equal(14, issuers.Count);
        Assert.Equal("11735975000265", issuers.Single(i => i.Id == "93").TaxId);
        Assert.EndsWith("/invent/docs/consultar/entidadesemissoras", handler.Request!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetXml_decodes_nfeProc()
    {
        var (client, handler) = CreateJson(Fixture("xml-authorized.json"));

        var bytes = await client.GetXmlAsync("9313310027");

        var text = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("<nfeProc", text);
        Assert.Contains("<nProt>135260011017951</nProt>", text);
        Assert.EndsWith("/invent/docs/consultar/xml", handler.Request!.RequestUri!.AbsolutePath);
        Assert.Equal("?batchId=9313310027&modelo=55", handler.Request.RequestUri.Query);
    }

    [Fact]
    public async Task GetPdf_returns_body_bytes()
    {
        var pdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x00, 0xFF };
        var (client, handler) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(pdf),
        });

        var bytes = await client.GetPdfAsync("9313310027");

        Assert.Equal(pdf, bytes);
        Assert.EndsWith("/invent/docs/consultar/pdf", handler.Request!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task M1_GetPdf_200_with_json_failure_is_a_refusal_with_the_addon_message()
    {
        var (client, _) = CreateJson("{\"sucesso\":false,\"menssagem\":\"Documento não foi autorizado! :: at Invent.Pdf\"}");

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetPdfAsync("9313310028"));

        Assert.False(ex.Transient);
        Assert.Equal("Documento não foi autorizado!", ex.Message);
    }

    [Fact]
    public async Task M1_GetPdf_200_with_something_that_is_not_a_pdf_is_refused()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>erro</html>", Encoding.UTF8, "text/html"),
        });

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetPdfAsync("9313310027"));

        Assert.False(ex.Transient);
        Assert.Equal("O TaxPlus não devolveu o DANFE.", ex.Message);
    }

    [Fact]
    public async Task GetPdf_unauthorized_document_is_a_refusal_with_the_addon_message()
    {
        var (client, _) = CreateJson(
            "{\"error\":\"Falha ao gerar. Documento não foi autorizado! Verifique.\"}",
            HttpStatusCode.InternalServerError);

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetPdfAsync("9313310028"));

        Assert.False(ex.Transient);
        Assert.Contains("Documento não foi autorizado", ex.Message);
    }

    [Fact]
    public async Task RequestCancellation_posts_batch_model_and_reason()
    {
        var (client, handler) = CreateJson(Fixture("cancelar-accepted.json"));

        await client.RequestCancellationAsync("9313310027", "Erro de digitação no pedido");

        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.EndsWith("/invent/docs/cancelar", handler.Request.RequestUri!.AbsolutePath);
        using var body = System.Text.Json.JsonDocument.Parse(handler.Body!);
        Assert.Equal("9313310027", body.RootElement.GetProperty("batchId").GetString());
        Assert.Equal("55", body.RootElement.GetProperty("modelo").GetString());
        Assert.Equal("Erro de digitação no pedido", body.RootElement.GetProperty("motivo").GetString());
    }

    [Fact]
    public async Task RequestCancellation_business_error_is_a_clean_refusal()
    {
        var (client, _) = CreateJson(
            "{\"sucesso\":false,\"menssagem\":\"Erro ao cancelar. Motivo do cancelamento não informado! :: em TaxOne.Nfe.Cancelar linha 42\"}");

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(
            () => client.RequestCancellationAsync("9313310027", "x"));

        Assert.False(ex.Transient);
        Assert.Contains("Motivo do cancelamento não informado!", ex.Message);
        Assert.DoesNotContain("::", ex.Message);
        Assert.DoesNotContain("TaxOne", ex.Message);
    }

    [Fact]
    public async Task Service_unavailable_is_transient()
    {
        var (client, _) = CreateJson("{\"msg\":\"Servidor sob carga. Tente novamente.\"}", HttpStatusCode.ServiceUnavailable);

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetDocumentAsync("1"));

        Assert.True(ex.Transient);
        Assert.Equal(TaxPlusApiOptions.UnavailableMessage, ex.Message);
    }

    [Fact]
    public async Task Timeout_is_transient()
    {
        var (client, _) = Create(_ => throw new TaskCanceledException("timeout"));

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetDocumentAsync("1"));

        Assert.True(ex.Transient);
        Assert.Equal(TaxPlusApiOptions.UnavailableMessage, ex.Message);
    }

    [Fact]
    public async Task Connection_failure_is_transient()
    {
        var (client, _) = Create(_ => throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetIssuersAsync());

        Assert.True(ex.Transient);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_swallowed()
    {
        var (client, _) = Create(_ => throw new TaskCanceledException("cancelado"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetDocumentAsync("1", cts.Token));
    }

    [Fact]
    public async Task Unauthorized_is_a_refusal_about_the_token_without_leaking_it()
    {
        var (client, _) = Create(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetDocumentAsync("1"));

        Assert.False(ex.Transient);
        Assert.Equal("O TaxPlus recusou o token da API.", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Fact]
    public async Task BadRequest_surfaces_msg()
    {
        var (client, _) = CreateJson(
            "{\"msg\":\"Não foi encontrado o ambiente [SBO_X] configurado no API\"}", HttpStatusCode.BadRequest);

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetDocumentAsync("1"));

        Assert.False(ex.Transient);
        Assert.Equal("Não foi encontrado o ambiente [SBO_X] configurado no API", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Fact]
    public async Task Unconfigured_options_refuse_without_calling_the_api()
    {
        var handler = new FakeHandler(_ => Json("{}"));
        var client = new TaxPlusApiClient(new HttpClient(handler), new TaxPlusApiOptions(null, null, "SBO_X"));

        var ex = await Assert.ThrowsAsync<TaxPlusApiException>(() => client.GetDocumentAsync("1"));

        Assert.False(ex.Transient);
        Assert.Contains("SAPB1:TaxPlusApi:Url", ex.Message);
        Assert.Null(handler.Request);
    }
}
