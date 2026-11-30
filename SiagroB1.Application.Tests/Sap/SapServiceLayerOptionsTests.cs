using System.Globalization;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Peças puras do cliente da Service Layer (GAC-1226 parte B): guarda de ambiente, leitura do
/// erro do SAP, tradução de falha em exceção e o JSON trocado com a Service Layer. Nenhum teste
/// fala com o SAP.
/// </summary>
public class SapServiceLayerOptionsTests
{
    private const string Url = "https://sap.local:50000/b1s/v2/";

    private static SapServiceLayerOptions Options(
        string? companyDb = "SBO_YOKOTOBI_PRD",
        string? password = "x",
        string? sapDb = "Server=sap.local,1433;Database=SBO_YOKOTOBI_PRD;User Id=u;TrustServerCertificate=True;")
    {
        var values = new Dictionary<string, string?>
        {
            ["SAPB1:ServiceLayerUrl"] = Url,
            ["SAPB1:CompanyDB"] = companyDb,
            ["SAPB1:UserName"] = "manager",
            ["SAPB1:Password"] = password,
            ["SAPB1:AllowUntrustedCertificate"] = "true",
            ["ConnectionStrings:SapDB"] = sapDb
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return SapServiceLayerOptions.From(configuration);
    }

    [Fact]
    public void Configuration_is_read_from_the_sapb1_section_and_the_sql_connection_string()
    {
        var options = Options();

        Assert.Equal(Url, options.Url);
        Assert.Equal("SBO_YOKOTOBI_PRD", options.CompanyDb);
        Assert.Equal("manager", options.UserName);
        Assert.True(options.AllowUntrustedCertificate);
        Assert.Equal("SBO_YOKOTOBI_PRD", options.SapDatabase);
        Assert.True(options.IsConfigured);
        Assert.Null(options.WriteBlockReason);
    }

    [Fact]
    public void Company_db_different_from_the_sql_database_blocks_writing()
    {
        var options = Options(companyDb: "SBO_YOKOTOBI_YJ_TST");

        Assert.Contains("SBO_YOKOTOBI_YJ_TST", options.WriteBlockReason);
        Assert.Contains("SBO_YOKOTOBI_PRD", options.WriteBlockReason);
        Assert.Throws<DefaultException>(options.EnsureWritable);
    }

    [Fact]
    public void Same_database_in_another_case_allows_writing()
    {
        var options = Options(companyDb: "sbo_yokotobi_prd");

        Assert.Null(options.WriteBlockReason);
        options.EnsureWritable();
    }

    [Fact]
    public void Missing_password_is_not_configured()
    {
        var options = Options(password: "");

        Assert.False(options.IsConfigured);
        Assert.NotNull(options.WriteBlockReason);
        Assert.Contains("SAPB1:Password", options.WriteBlockReason);
        Assert.Throws<DefaultException>(options.EnsureWritable);
    }

    [Fact]
    public void Missing_sql_database_blocks_writing_because_the_environment_cannot_be_checked()
    {
        var options = Options(sapDb: null);

        Assert.True(options.IsConfigured);
        Assert.NotNull(options.WriteBlockReason);
    }

    [Fact]
    public void Password_never_appears_in_the_text_of_the_options()
    {
        var options = Options(password: "s3gr3do-sap", companyDb: "OUTRO");

        Assert.DoesNotContain("s3gr3do-sap", options.ToString());
        Assert.DoesNotContain("s3gr3do-sap", options.WriteBlockReason);
    }

    [Fact]
    public void Error_body_of_the_service_layer_yields_the_original_message()
    {
        var body = """{"error":{"code":"-5002","message":"1320000258 - Select business partner assigned to specified branch '3'"}}""";

        Assert.Equal("1320000258 - Select business partner assigned to specified branch '3'", SapServiceLayerError.Parse(body));
    }

    [Fact]
    public void Error_body_with_the_message_as_an_object_yields_its_value()
    {
        var body = """{"error":{"code":-5002,"message":{"lang":"en-us","value":"Invalid BP code"}}}""";

        Assert.Equal("Invalid BP code", SapServiceLayerError.Parse(body));
    }

    [Theory]
    [InlineData("<html>Bad Gateway</html>")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("""{"value":[]}""")]
    public void Body_that_is_not_json_yields_null(string? body)
    {
        Assert.Null(SapServiceLayerError.Parse(body));
    }

    [Fact]
    public void Refusal_with_a_sap_message_is_a_definite_error()
    {
        var error = SapServiceLayerError.Translate(400, "Invalid BP code", isWrite: true);

        var refusal = Assert.IsType<DefaultException>(error);
        Assert.Equal("O SAP recusou: Invalid BP code", refusal.Message);
    }

    [Theory]
    [InlineData(null)]   // timeout ou falha de conexão: nenhuma resposta
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    public void Write_without_an_answer_from_sap_has_an_unknown_result(int? status)
    {
        Assert.IsType<SapResultUnknownException>(SapServiceLayerError.Translate(status, null, isWrite: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(503)]
    public void Read_without_an_answer_from_sap_is_a_plain_error(int? status)
    {
        Assert.IsType<DefaultException>(SapServiceLayerError.Translate(status, null, isWrite: false));
    }

    [Fact]
    public void Client_error_without_a_sap_message_is_a_definite_error()
    {
        var error = SapServiceLayerError.Translate(405, null, isWrite: true);

        Assert.IsType<DefaultException>(error);
        Assert.Contains("405", error.Message);
    }

    [Fact]
    public void Draft_json_uses_invariant_numbers_and_omits_missing_optional_fields()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
        try
        {
            var draft = new SapDraftRequest("oInvoices", "C0001", 3, "2026-11-27", 42, -1, "SIAGRO CG000123", null,
                new SapDraftTaxExtension("CIF", null, null, null, 30000.5m, 30120.25m),
                [new SapDraftLine("SOJA", 500.125m, 150.75m, "01", 9)]);

            var json = B1SLayerServiceLayerClient.SerializeDraft(draft);

            Assert.Contains("\"Quantity\":500.125", json);
            Assert.Contains("\"UnitPrice\":150.75", json);
            Assert.Contains("\"NetWeight\":30000.5", json);
            Assert.Contains("\"BPL_IDAssignedToInvoice\":3", json);
            Assert.DoesNotContain("ClosingRemarks", json);
            Assert.DoesNotContain("Carrier", json);
            Assert.DoesNotContain("VehicleState", json);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Created_document_is_read_from_the_service_layer_answer()
    {
        var json = """
            {"odata.metadata":"x","DocEntry":77,"DocNum":1500,"DocTotal":75375.5,"SequenceSerial":9001,"SeriesString":"1",
             "Comments":"SIAGRO CG000123","DocumentLines":[{"LineNum":0,"TaxCode":"5101-001","CFOPCode":"5101"}]}
            """;

        var document = B1SLayerServiceLayerClient.ParseDocument(json);

        Assert.Equal(77, document.DocEntry);
        Assert.Equal(1500, document.DocNum);
        Assert.Equal(75375.5m, document.DocTotal);
        Assert.Equal(9001, document.SequenceSerial);
        Assert.Equal("1", document.SeriesString);
        Assert.Equal("5101", Assert.Single(document.DocumentLines).CFOPCode);
    }

    [Fact]
    public void Draft_search_takes_the_most_recent_open_invoice_draft()
    {
        var json = """
            {"value":[
              {"DocEntry":10,"DocTotal":1,"Comments":"SIAGRO CG1","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":30,"DocTotal":3,"Comments":"SIAGRO CG1","DocumentStatus":"bost_Close","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":25,"DocTotal":2,"Comments":"SIAGRO CG1","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":40,"DocTotal":4,"Comments":"SIAGRO CG1","DocumentStatus":"bost_Open","DocObjectCode":"oOrders","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(25, B1SLayerServiceLayerClient.PickLatestDraft(json, "CG1")!.DocEntry);
    }

    [Fact]
    public void Reference_that_is_a_prefix_of_another_does_not_pick_the_other_document()
    {
        // contains(Comments,'SIAGRO CG1') no servidor também traz "SIAGRO CG12".
        var json = """
            {"value":[
              {"DocEntry":50,"DocTotal":1,"Comments":"SIAGRO CG12 carga 12","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":20,"DocTotal":1,"Comments":"Venda SIAGRO CG1\nplaca ABC","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]},
              {"DocEntry":60,"DocTotal":1,"Comments":"SIAGRO CG1-X","DocumentStatus":"bost_Open","DocObjectCode":"oInvoices","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(20, B1SLayerServiceLayerClient.PickLatestDraft(json, "CG1")!.DocEntry);
        Assert.Equal(50, B1SLayerServiceLayerClient.PickLatestDraft(json, "CG12")!.DocEntry);
        Assert.Null(B1SLayerServiceLayerClient.PickLatestDraft(json, "CG"));
    }

    [Fact]
    public void Invoice_search_ignores_the_cancellation_document_and_takes_the_most_recent()
    {
        var json = """
            {"value":[
              {"DocEntry":5,"DocNum":100,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csNo","DocumentLines":[]},
              {"DocEntry":9,"DocNum":101,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csCancellation","DocumentLines":[]},
              {"DocEntry":7,"DocNum":102,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csNo","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(7, B1SLayerServiceLayerClient.PickLatestInvoice(json, "CG1")!.DocEntry);
        Assert.Null(B1SLayerServiceLayerClient.PickLatestInvoice("""{"value":[]}""", "CG1"));
    }

    [Fact]
    public void Invoice_search_prefers_the_invoice_that_is_not_cancelled()
    {
        var json = """
            {"value":[
              {"DocEntry":8,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csYes","DocumentLines":[]},
              {"DocEntry":9,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csCancellation","DocumentLines":[]},
              {"DocEntry":6,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csNo","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(6, B1SLayerServiceLayerClient.PickLatestInvoice(json, "CG1")!.DocEntry);
    }

    [Fact]
    public void Invoice_search_still_returns_a_cancelled_original_when_it_is_the_only_one()
    {
        var json = """
            {"value":[
              {"DocEntry":8,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csYes","DocumentLines":[]},
              {"DocEntry":9,"DocTotal":10,"Comments":"SIAGRO CG1","CancelStatus":"csCancellation","DocumentLines":[]}
            ]}
            """;

        Assert.Equal(8, B1SLayerServiceLayerClient.PickLatestInvoice(json, "CG1")!.DocEntry);
    }

    [Theory]
    [InlineData("""{"DocNum":1500,"DocTotal":10,"DocumentLines":[]}""")]
    [InlineData("""{"DocEntry":0,"DocTotal":10}""")]
    [InlineData("""{"DocEntry":77,"DocTot""")]
    [InlineData("null")]
    public void Created_draft_answer_without_a_valid_doc_entry_has_an_unknown_result(string json)
    {
        Assert.Throws<SapResultUnknownException>(() => B1SLayerServiceLayerClient.ParseDocument(json));
    }

    [Fact]
    public void Write_with_a_success_status_but_unreadable_answer_has_an_unknown_result()
    {
        // FlurlParsingException de um 201 truncado: o esboço foi criado.
        Assert.IsType<SapResultUnknownException>(SapServiceLayerError.Translate(201, null, isWrite: true));
    }

    [Fact]
    public void Server_error_with_a_sap_message_is_a_definite_refusal()
    {
        // Decisão registrada: corpo de erro do SAP = ele avaliou e recusou, mesmo com 5xx.
        var error = SapServiceLayerError.Translate(500, "-5002 Invalid tax code", isWrite: true);

        Assert.Equal("O SAP recusou: -5002 Invalid tax code", Assert.IsType<DefaultException>(error).Message);
    }

    // SLException sem texto do SAP: Exception.Message nunca é vazio, e não pode virar
    // "O SAP recusou: Exception of type ...". Testa a parte pura (sem montar Flurl/SLException).
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", "<html>Bad gateway</html>")]
    [InlineData(null, 503)]
    public void Sl_error_without_a_sap_text_on_a_write_has_an_unknown_result(string? detailsText, object? statusOrBody)
    {
        int? status = statusOrBody as int?;
        var body = statusOrBody as string;

        var error = B1SLayerServiceLayerClient.TranslateSlError(
            status, detailsText, body, isWrite: true, new Exception("Exception of type 'B1SLayer.SLException' was thrown."));

        Assert.IsType<SapResultUnknownException>(error);
    }

    [Fact]
    public void Sl_error_with_a_sap_text_is_a_definite_refusal()
    {
        var error = B1SLayerServiceLayerClient.TranslateSlError(null, "Invalid BP code", null, isWrite: true, new Exception());

        Assert.Equal("O SAP recusou: Invalid BP code", Assert.IsType<DefaultException>(error).Message);
    }

    [Fact]
    public void Sl_error_with_empty_details_falls_back_to_the_raw_body()
    {
        var error = B1SLayerServiceLayerClient.TranslateSlError(
            500, "", """{"error":{"code":-1,"message":{"lang":"en-us","value":"-10 Item inactive"}}}""",
            isWrite: true, new Exception());

        Assert.Equal("O SAP recusou: -10 Item inactive", Assert.IsType<DefaultException>(error).Message);
    }

    [Fact]
    public void Sl_error_without_a_sap_text_on_a_4xx_is_a_refusal_without_the_exception_message()
    {
        var error = B1SLayerServiceLayerClient.TranslateSlError(
            400, null, null, isWrite: true, new Exception("Exception of type 'B1SLayer.SLException' was thrown."));

        Assert.Equal("O SAP recusou a requisição (HTTP 400).", Assert.IsType<DefaultException>(error).Message);
    }

    [Fact]
    public void Unexpected_failure_while_writing_has_an_unknown_result_but_caller_cancellation_does_not()
    {
        Assert.True(B1SLayerServiceLayerClient.IsUnexpectedWriteFailure(new IOException("reset"), isWrite: true, cancelledByCaller: false));
        Assert.True(B1SLayerServiceLayerClient.IsUnexpectedWriteFailure(new TaskCanceledException(), isWrite: true, cancelledByCaller: false));
        Assert.False(B1SLayerServiceLayerClient.IsUnexpectedWriteFailure(new TaskCanceledException(), isWrite: true, cancelledByCaller: true));
        Assert.False(B1SLayerServiceLayerClient.IsUnexpectedWriteFailure(new DefaultException("x"), isWrite: true, cancelledByCaller: false));
        Assert.False(B1SLayerServiceLayerClient.IsUnexpectedWriteFailure(new SapResultUnknownException("x"), isWrite: true, cancelledByCaller: false));
        Assert.False(B1SLayerServiceLayerClient.IsUnexpectedWriteFailure(new IOException("reset"), isWrite: false, cancelledByCaller: false));
    }

    [Fact]
    public void Reference_filter_escapes_quotes()
    {
        Assert.Equal("contains(Comments,'SIAGRO O''BRIEN') and CardCode eq 'C''1'",
            B1SLayerServiceLayerClient.ReferenceFilter("O'BRIEN", "C'1"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Reference_filter_without_card_code_searches_by_the_reference_only(string? cardCode)
    {
        // Limpeza de órfãos (B12): o documento do esboço órfão pode não existir mais, e com ele o cliente.
        Assert.Equal("contains(Comments,'SIAGRO A1B2C3D4E5F6')",
            B1SLayerServiceLayerClient.ReferenceFilter("A1B2C3D4E5F6", cardCode));
    }

    // ---- F2 (R19): situação do esboço pelo DocEntry ----

    [Theory]
    [InlineData("""{"DocEntry":131416,"DocumentStatus":"bost_Open"}""", SapDraftState.Open)]
    [InlineData("""{"DocEntry":131416,"DocumentStatus":"bost_Close"}""", SapDraftState.Closed)]
    [InlineData("""{"DocEntry":131416,"DocumentStatus":"bost_Paid"}""", SapDraftState.Closed)]
    [InlineData("""{"error":{"code":-2028,"message":{"lang":"en-us","value":"No matching records found"}}}""", SapDraftState.NotFound)]
    // Respostas reais da Service Layer da base de teste (27/11/2026): esboço efetivado e esboço apagado (404).
    [InlineData("""{"odata.metadata":"$metadata#Drafts/@Element","DocEntry":131416,"DocumentStatus":"bost_Close","DocObjectCode":"oInvoices"}""", SapDraftState.Closed)]
    [InlineData("""{"error":{"code":"-2028","details":[{"code":"","message":""}],"message":"Entity with the specified value does not exist or the navigation property has no content."}}""", SapDraftState.NotFound)]
    public void Draft_state_is_read_from_the_document_status_or_the_404_body(string json, SapDraftState expected)
    {
        Assert.Equal(expected, B1SLayerServiceLayerClient.ParseDraftState(json));
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("""{"DocEntry":131416}""")]
    [InlineData("")]
    [InlineData("   ")]
    // 404 com corpo de erro que não é o -2028 do SAP (proxy, rota errada): não prova que o esboço não existe.
    [InlineData("""{"error":{"code":"-1","message":"Not Found"}}""")]
    [InlineData("""{"error":"Not Found"}""")]
    public void Unreadable_draft_state_decides_nothing_and_stops_the_round(string body)
    {
        var error = Assert.Throws<DefaultException>(() => B1SLayerServiceLayerClient.ParseDraftState(body));

        Assert.True(SapServiceLayerError.StopsTheRound(error));
    }

    // ---- F9: login recusado para a rodada; marca sem depender do texto ----

    [Theory]
    [InlineData(401, "/b1s/v2/Invoices", "Invalid session")]
    [InlineData(401, "/b1s/v2/Drafts", null)]
    [InlineData(400, "/b1s/v2/Login", "Invalid login credential")]
    public void Refused_login_is_a_definite_refusal_that_stops_the_round(int status, string path, string? sapText)
    {
        var error = B1SLayerServiceLayerClient.TranslateSlError(status, sapText, null, isWrite: true, new Exception(), path);

        var refusal = Assert.IsType<DefaultException>(error);
        Assert.StartsWith(SapServiceLayerError.LoginRefusedMessage, refusal.Message);
        Assert.Equal(SapServiceLayerUnavailability.LoginRefused, SapServiceLayerError.UnavailabilityOf(refusal));
        Assert.True(SapServiceLayerError.StopsTheRound(refusal));
    }

    [Fact]
    public void Refusal_of_a_document_is_not_a_login_refusal_and_does_not_stop_the_round()
    {
        var error = B1SLayerServiceLayerClient.TranslateSlError(400, "Invalid BP code", null, isWrite: true, new Exception(),
            "/b1s/v2/Drafts");

        Assert.Equal("O SAP recusou: Invalid BP code", error.Message);
        Assert.Null(SapServiceLayerError.UnavailabilityOf(error));
        Assert.False(SapServiceLayerError.StopsTheRound(error));
    }

    [Theory]
    [InlineData(null, SapServiceLayerUnavailability.NoResponse)]
    [InlineData(503, SapServiceLayerUnavailability.ServiceFailed)]
    public void Read_without_an_answer_carries_the_unavailability_mark(int? status, SapServiceLayerUnavailability reason)
    {
        var error = SapServiceLayerError.Translate(status, null, isWrite: false);

        Assert.Equal(reason, SapServiceLayerError.UnavailabilityOf(error));
        Assert.True(SapServiceLayerError.StopsTheRound(error));
    }
}
