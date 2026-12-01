using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Limpeza dos esboços órfãos do SAP (GAC-1226 parte B, B12): esboço criado pelo faturamento cujo documento não
/// existe (faturamento desfeito com a compensação falhando, timeout, queda do processo). Nunca apaga o esboço de um
/// faturamento em andamento (15 minutos), nem o esboço atual de um documento, nem um esboço que virou nota.
/// </summary>
public class SapDraftOrphanCleanerTests
{
    private const int DraftEntry = 131416;

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ServiceProvider _provider;
    private readonly FakeSapServiceLayerClient _sap = new();
    private readonly SapDocumentRequestLog _log;

    private static readonly DateTime Now = new(2026, 11, 27, 9, 0, 0);

    public SapDraftOrphanCleanerTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        _provider = services.BuildServiceProvider();
        _log = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());
    }

    /// <summary>Relógio cujo horário local é <see cref="Now"/> (o registro grava CreatedAt em horário local).</summary>
    private sealed class LocalClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Now.AddHours(3), DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    private static readonly SapServiceLayerOptions Writable =
        new("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST");

    private SapDraftOrphanCleaner Cleaner(ISapServiceLayerClient? sap = null, SapServiceLayerOptions? options = null,
        SapInvoiceDraftKeyLookup? draftKeyLookup = null) =>
        new(new AppDbContext(TestDb.Options(_dbName)), sap ?? _sap, _log, new LocalClock(),
            NullLogger<SapDraftOrphanCleaner>.Instance, options ?? Writable, draftKeyLookup);

    private async Task<SapDocumentRequest> AddRequestAsync(int ageMinutes, SapRequestStatus status = SapRequestStatus.Succeeded,
        int? draftEntry = DraftEntry, Guid? documentKey = null, string reference = "A1B2C3D4E5F6",
        SapRequestOperation operation = SapRequestOperation.CreateDraft)
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        var request = new SapDocumentRequest
        {
            DocumentType = SapRequestDocumentType.SalesInvoice,
            DocumentKey = documentKey ?? Guid.NewGuid(),
            Operation = operation,
            Reference = reference,
            Status = status,
            SapDraftEntry = draftEntry,
            CreatedBy = "tester",
            CreatedAt = Now.AddMinutes(-ageMinutes),
        };
        db.SapDocumentRequests.Add(request);
        await db.SaveChangesAsync();
        return request;
    }

    private async Task<SalesInvoice> AddDocumentAsync(int? draftEntry, int? docEntry = null)
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C0001", BranchCode = "3", InvoiceNumber = "DS000001",
            InvoiceStatus = InvoiceStatus.Confirmed, SapDraftEntry = draftEntry, SapDocEntry = docEntry,
        };
        db.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice;
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        return await db.SapDocumentRequests.AsNoTracking().ToListAsync();
    }

    private static SapDocumentResult Draft(int entry = DraftEntry) => new(entry, null, 100m, null, null, []);

    [Fact]
    public async Task Orphan_draft_is_deleted_once()
    {
        var request = await AddRequestAsync(ageMinutes: 20);
        _sap.DraftByReference = Draft();

        await Cleaner().ExecuteAsync(CancellationToken.None);
        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], _sap.DeletedDrafts);
        Assert.Equal(1, _sap.InvoiceLookups);
        var deletion = Assert.Single(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
        Assert.Equal(request.Reference, deletion.Reference);
        Assert.Equal(request.DocumentKey, deletion.DocumentKey);
        Assert.Equal(DraftEntry, deletion.SapDraftEntry);
    }

    [Fact]
    public async Task Draft_of_a_billing_still_in_flight_is_not_deleted()
    {
        await AddRequestAsync(ageMinutes: 1);
        await AddRequestAsync(ageMinutes: 1, SapRequestStatus.Pending, draftEntry: null, reference: "000000000001");
        _sap.DraftByReference = Draft();

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(0, _sap.InvoiceLookups);
    }

    [Fact]
    public async Task Draft_that_became_an_invoice_is_never_deleted()
    {
        var request = await AddRequestAsync(ageMinutes: 20);
        _sap.InvoiceByReference = new SapDocumentResult(310026, 310026, 100m, 198233, "1", []);
        _sap.DraftByReference = Draft();

        await Cleaner().ExecuteAsync(CancellationToken.None);
        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(1, _sap.InvoiceLookups);
        var row = (await RequestsAsync()).Single(r => r.Key == request.Key);
        Assert.Equal(310026, row.SapDocEntry);
        Assert.Contains("sem documento no Siagro", row.LastError);
    }

    [Fact]
    public async Task Current_draft_of_an_existing_document_is_never_looked_up()
    {
        var document = await AddDocumentAsync(DraftEntry);
        await AddRequestAsync(ageMinutes: 60, documentKey: document.Key);
        _sap.DraftByReference = Draft();

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(0, _sap.InvoiceLookups);
    }

    [Fact]
    public async Task Draft_already_deleted_by_the_reversal_is_not_looked_up_again()
    {
        var document = await AddDocumentAsync(draftEntry: null);
        await AddRequestAsync(ageMinutes: 60, documentKey: document.Key);
        await AddRequestAsync(ageMinutes: 30, documentKey: document.Key, operation: SapRequestOperation.DeleteDraft);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Equal(0, _sap.InvoiceLookups);
    }

    [Fact]
    public async Task Pending_request_whose_draft_exists_in_sap_is_deleted()
    {
        // R12: queda do processo entre a resposta do SAP e o fechamento do pedido — o esboço existe sem o Siagro saber.
        await AddRequestAsync(ageMinutes: 20, SapRequestStatus.Pending, draftEntry: null);
        _sap.DraftByReference = Draft(131500);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Equal([131500], _sap.DeletedDrafts);
    }

    [Fact]
    public async Task Unknown_request_of_the_documents_current_draft_is_kept_and_completed()
    {
        var document = await AddDocumentAsync(DraftEntry);
        var request = await AddRequestAsync(ageMinutes: 20, SapRequestStatus.Unknown, draftEntry: null, documentKey: document.Key);
        _sap.DraftByReference = Draft();

        await Cleaner().ExecuteAsync(CancellationToken.None);
        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(1, _sap.InvoiceLookups);
        var row = (await RequestsAsync()).Single(r => r.Key == request.Key);
        Assert.Equal(SapRequestStatus.Succeeded, row.Status);
        Assert.Equal(DraftEntry, row.SapDraftEntry);
    }

    [Theory]
    [InlineData(SapRequestStatus.Unknown, null)]
    [InlineData(SapRequestStatus.Succeeded, DraftEntry)]
    public async Task Nothing_in_sap_marks_the_request_resolved_keeping_its_status(SapRequestStatus status, int? draftEntry)
    {
        var request = await AddRequestAsync(ageMinutes: 20, status, draftEntry: draftEntry);

        await Cleaner().ExecuteAsync(CancellationToken.None);
        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(1, _sap.InvoiceLookups);
        var row = (await RequestsAsync()).Single(r => r.Key == request.Key);
        Assert.Equal(status, row.Status);
        Assert.StartsWith("Limpeza de esboços:", row.LastError);
    }

    [Fact]
    public async Task Invoice_that_is_the_documents_own_is_not_reported_as_without_document()
    {
        var document = await AddDocumentAsync(draftEntry: 131000, docEntry: 310026);
        var request = await AddRequestAsync(ageMinutes: 20, SapRequestStatus.Unknown, draftEntry: null, documentKey: document.Key);
        _sap.InvoiceByReference = new SapDocumentResult(310026, 310026, 100m, 198233, "1", []);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        var row = (await RequestsAsync()).Single(r => r.Key == request.Key);
        Assert.Equal(SapRequestStatus.Succeeded, row.Status);
        Assert.Equal(310026, row.SapDocEntry);
        Assert.Null(row.LastError);
    }

    [Fact]
    public async Task Invoice_is_not_adopted_when_the_current_drafts_reference_is_unknown()
    {
        // O pedido do esboço atual D2 perdeu o número (Unknown, sem esboço); o pedido incerto R1 virou a nota I1. Sem
        // prova de que I1 é do documento, R1 não recebe D2: a sincronização não pode adotar I1 com D2 talvez aberto.
        const int currentDraft = 131500;
        var document = await AddDocumentAsync(currentDraft);
        await AddRequestAsync(ageMinutes: 5, SapRequestStatus.Unknown, draftEntry: null, documentKey: document.Key,
            reference: "D2D2D2D2D2D2");
        var r1 = await AddRequestAsync(ageMinutes: 30, SapRequestStatus.Unknown, draftEntry: null, documentKey: document.Key);
        _sap.InvoiceByReference = new SapDocumentResult(310026, 310026, 100m, 198233, "1", []);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        var row = (await RequestsAsync()).Single(r => r.Key == r1.Key);
        Assert.Null(row.SapDraftEntry);
        Assert.Equal(310026, row.SapDocEntry);
        Assert.Contains("Precisa de conferência", row.LastError);
        Assert.Contains("DS000001", row.LastError);
        Assert.Null(await _log.FindDraftReferenceAsync(document.Key, currentDraft));
    }

    [Fact]
    public async Task Extra_invoice_of_an_existing_document_names_the_document()
    {
        var document = await AddDocumentAsync(draftEntry: null, docEntry: 310026);
        var request = await AddRequestAsync(ageMinutes: 20, documentKey: document.Key);
        _sap.InvoiceByReference = new SapDocumentResult(310099, 310099, 100m, 198240, "1", []);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        var row = (await RequestsAsync()).Single(r => r.Key == request.Key);
        Assert.Equal(310099, row.SapDocEntry);
        Assert.DoesNotContain("sem documento no Siagro", row.LastError);
        Assert.Contains("DS000001", row.LastError);
    }

    [Fact]
    public async Task Failure_on_one_request_does_not_stop_the_others()
    {
        // Erro ligado a um pedido (recusa do SAP para o filtro dele), não falta de conexão.
        await AddRequestAsync(ageMinutes: 30, reference: "BAD000000000");
        await AddRequestAsync(ageMinutes: 20, draftEntry: 131500, reference: "GOOD00000000");
        var sap = new ScriptedSap { Failing = { "BAD000000000" }, Drafts = { ["GOOD00000000"] = Draft(131500) } };

        await Cleaner(sap).ExecuteAsync(CancellationToken.None);

        Assert.Equal([131500], sap.DeletedDrafts);
        // O que falhou continua candidato para a próxima rodada.
        Assert.DoesNotContain(await RequestsAsync(), r => r.Reference == "BAD000000000" && r.Operation == SapRequestOperation.DeleteDraft);
    }

    public static TheoryData<Exception> RoundStoppingFailures() =>
    [
        new HttpRequestException("SAP fora do ar"),
        SapServiceLayerError.Translate(null, null, isWrite: false),
        SapServiceLayerError.LoginRefused("Invalid login credential"),
    ];

    [Theory]
    [MemberData(nameof(RoundStoppingFailures))]
    public async Task Connectivity_or_refused_login_stops_the_cleaner_for_this_round(Exception failure)
    {
        // F10/F9: com a Service Layer fora do ar (ou o login recusado) os demais pedidos ficam para a próxima rodada —
        // repetir o login a cada pedido pode bloquear o usuário do SAP.
        await AddRequestAsync(ageMinutes: 30, reference: "BAD000000000");
        await AddRequestAsync(ageMinutes: 20, draftEntry: 131500, reference: "GOOD00000000");
        var sap = new ScriptedSap
        {
            Failing = { "BAD000000000" }, Failure = failure, Drafts = { ["GOOD00000000"] = Draft(131500) },
        };

        await Cleaner(sap).ExecuteAsync(CancellationToken.None);

        Assert.Empty(sap.DeletedDrafts);
        Assert.Equal(["BAD000000000"], sap.Lookups);
    }

    [Fact]
    public async Task Service_layer_not_writable_does_nothing()
    {
        await AddRequestAsync(ageMinutes: 20);
        _sap.DraftByReference = Draft();
        var notWritable = new SapServiceLayerOptions("https://sap:50000/b1s/v1/", "SBO_PROD", "manager", "secret", false, "SBO_TEST");

        await Cleaner(options: notWritable).ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.Equal(0, _sap.InvoiceLookups);
    }

    /// <summary>Service Layer de mentira com resposta por referência.</summary>
    private sealed class ScriptedSap : ISapServiceLayerClient
    {
        public HashSet<string> Failing { get; } = [];
        public Dictionary<string, SapDocumentResult> Drafts { get; } = [];
        public List<int> DeletedDrafts { get; } = [];
        public List<string> Lookups { get; } = [];

        /// <summary>Falha das referências em <see cref="Failing"/>; padrão: erro ligado ao pedido, não conectividade.</summary>
        public Exception Failure { get; set; } = new DefaultException("O SAP recusou: filtro inválido");

        public Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default) =>
            throw new InvalidOperationException("a limpeza nunca cria esboço");

        public Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default)
        {
            DeletedDrafts.Add(draftEntry);
            return Task.CompletedTask;
        }

        public Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default) =>
            throw new InvalidOperationException("a limpeza nunca efetiva esboço");

        public Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default) =>
            throw new InvalidOperationException("a limpeza nunca cancela nota");

        public Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default) =>
            Failing.Contains(reference) ? throw Failure
                : Task.FromResult(Drafts.GetValueOrDefault(reference));

        public Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string? cardCode, CancellationToken ct = default)
        {
            Lookups.Add(reference);
            return Failing.Contains(reference) ? throw Failure : Task.FromResult<SapDocumentResult?>(null);
        }

        public Task<SapDraftState> GetDraftStateAsync(int draftEntry, CancellationToken ct = default) =>
            throw new InvalidOperationException("a limpeza não lê a situação do esboço pelo DocEntry");

        // Só a nota de saída (os testes da limpeza da devolução usam o falso comum).
        public Task<SapDocumentResult?> FindDraftByReferenceAsync(
            string reference, string? cardCode, SapMarketingDocument document, CancellationToken ct = default) =>
            document == SapMarketingDocument.Invoice
                ? FindDraftByReferenceAsync(reference, cardCode, ct)
                : throw new InvalidOperationException("estes testes da limpeza só têm nota de saída");

        public Task<SapDocumentResult?> FindDocumentByReferenceAsync(
            SapMarketingDocument document, string reference, string? cardCode, CancellationToken ct = default) =>
            document == SapMarketingDocument.Invoice
                ? FindInvoiceByReferenceAsync(reference, cardCode, ct)
                : throw new InvalidOperationException("estes testes da limpeza só têm nota de saída");

        public Task CancelDocumentAsync(SapMarketingDocument document, int docEntry, CancellationToken ct = default) =>
            throw new InvalidOperationException("a limpeza nunca cancela nota");
    }

    [Fact]
    public async Task Orphan_draft_whose_invoice_is_found_by_draft_key_is_never_deleted()
    {
        // Comments da nota editado no SAP: a referência não acha a nota, mas o draftKey liga a nota ao esboço.
        var request = await AddRequestAsync(ageMinutes: 20);
        _sap.DraftByReference = Draft();
        using var sapDb = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sapDb, 310026, DraftEntry, 3, 100m);

        await Cleaner(draftKeyLookup: new SapInvoiceDraftKeyLookup(sapDb)).ExecuteAsync(CancellationToken.None);
        await Cleaner(draftKeyLookup: new SapInvoiceDraftKeyLookup(sapDb)).ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        var closed = Assert.Single(await RequestsAsync(), r => r.Key == request.Key);
        Assert.Equal(310026, closed.SapDocEntry);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, closed.LastError);
        Assert.Contains("Precisa de conferência", closed.LastError);
    }
}
