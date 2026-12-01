using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Limpeza de órfãos com o pedido da devolução (GAC-1226 fatia 2): o esboço é de nota de crédito, procurado entre os
/// esboços de nota de crédito, e a nota em <c>CreditNotes</c> — nunca em <c>Invoices</c>, onde não existiria e o esboço
/// seria lido como órfão por engano.
/// </summary>
public sealed class SapDraftOrphanCleanerSalesReturnTests : IDisposable
{
    private const int DraftEntry = 131500;
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0);

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ServiceProvider _provider;
    private readonly FakeSapServiceLayerClient _sap = new();
    private readonly SapDocumentRequestLog _log;

    public SapDraftOrphanCleanerSalesReturnTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDb.Options(_dbName)));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        _provider = services.BuildServiceProvider();
        _log = new SapDocumentRequestLog(_provider.GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext());
    }

    public void Dispose() => _provider.Dispose();

    private sealed class LocalClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Now.AddHours(3), DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(-3), "test-local", "test-local");
    }

    private SapDraftOrphanCleaner Cleaner(SapInvoiceDraftKeyLookup? draftKeyLookup = null) =>
        new(new AppDbContext(TestDb.Options(_dbName)), _sap, _log, new LocalClock(),
            NullLogger<SapDraftOrphanCleaner>.Instance,
            new SapServiceLayerOptions("https://sap:50000/b1s/v1/", "SBO_TEST", "manager", "secret", false, "SBO_TEST"),
            draftKeyLookup);

    private async Task<SapDocumentRequest> AddRequestAsync(SapRequestDocumentType type)
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        var request = new SapDocumentRequest
        {
            DocumentType = type, DocumentKey = Guid.NewGuid(), Operation = SapRequestOperation.CreateDraft,
            Reference = "A1B2C3D4E5F6", Status = SapRequestStatus.Succeeded, SapDraftEntry = DraftEntry,
            CreatedBy = "tester", CreatedAt = Now.AddMinutes(-20),
        };
        db.SapDocumentRequests.Add(request);
        await db.SaveChangesAsync();
        return request;
    }

    private async Task<List<SapDocumentRequest>> RequestsAsync()
    {
        await using var db = new AppDbContext(TestDb.Options(_dbName));
        return await db.SapDocumentRequests.AsNoTracking().ToListAsync();
    }

    private static SapDocumentResult Document(int entry) => new(entry, entry, 100m, null, null, []);

    [Fact]
    public async Task Orphan_credit_memo_draft_is_found_among_credit_memo_drafts_and_deleted()
    {
        var request = await AddRequestAsync(SapRequestDocumentType.SalesReturn);
        _sap.CreditMemoDraftByReference = Document(DraftEntry);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], _sap.DeletedDrafts);
        Assert.Equal(1, _sap.CreditMemoLookups);
        Assert.Equal(0, _sap.InvoiceLookups);
        var deletion = Assert.Single(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal(SapRequestDocumentType.SalesReturn, deletion.DocumentType);
        Assert.Equal(request.Reference, deletion.Reference);
        Assert.Equal(SapRequestStatus.Succeeded, deletion.Status);
    }

    [Fact]
    public async Task Credit_memo_already_created_from_the_draft_is_never_deleted()
    {
        var request = await AddRequestAsync(SapRequestDocumentType.SalesReturn);
        _sap.CreditMemoByReference = Document(18785);
        _sap.CreditMemoDraftByReference = Document(DraftEntry);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        var row = Assert.Single(await RequestsAsync());
        Assert.Equal(request.Key, row.Key);
        Assert.Equal(18785, row.SapDocEntry);
    }

    [Fact]
    public async Task Invoice_draft_with_the_same_reference_does_not_make_a_return_row_look_alive_or_dead()
    {
        // Esboço de NOTA DE SAÍDA aberto com a referência: para o pedido da devolução ele não existe.
        await AddRequestAsync(SapRequestDocumentType.SalesReturn);
        _sap.DraftByReference = Document(999);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, Assert.Single(await RequestsAsync()).LastError);
    }

    /// <summary>
    /// Task 14 (sobra da revisão da Task 13): o Comments da nota de crédito editado no SAP esconde a referência, mas o
    /// <c>ORIN.draftKey</c> ainda liga a nota ao esboço — o SAP apagaria até o esboço efetivado, então nada se apaga.
    /// </summary>
    [Fact]
    public async Task Credit_memo_draft_already_converted_by_orin_draft_key_is_never_deleted()
    {
        var request = await AddRequestAsync(SapRequestDocumentType.SalesReturn);
        _sap.CreditMemoDraftByReference = Document(DraftEntry);
        using var sapDb = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddCreditMemoAsync(sapDb, 18785, DraftEntry, 1, 100m);
        // Nota de SAÍDA com o mesmo draftKey: não é a nota de crédito e não decide nada aqui.
        await SapDraftKeyTestSupport.AddInvoiceAsync(sapDb, 310026, DraftEntry + 1, 1, 100m);

        await Cleaner(new SapInvoiceDraftKeyLookup(sapDb)).ExecuteAsync(CancellationToken.None);

        Assert.Empty(_sap.DeletedDrafts);
        var row = Assert.Single(await RequestsAsync());
        Assert.Equal(request.Key, row.Key);
        Assert.Equal(18785, row.SapDocEntry);
        Assert.StartsWith(SapDraftOrphanCleaner.ResolvedPrefix, row.LastError);
    }

    [Fact]
    public async Task Credit_memo_draft_is_deleted_when_only_an_invoice_has_its_draft_key()
    {
        await AddRequestAsync(SapRequestDocumentType.SalesReturn);
        _sap.CreditMemoDraftByReference = Document(DraftEntry);
        using var sapDb = SapDraftKeyTestSupport.CreateSapDb();
        await SapDraftKeyTestSupport.AddInvoiceAsync(sapDb, 310026, DraftEntry, 1, 100m);

        await Cleaner(new SapInvoiceDraftKeyLookup(sapDb)).ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], _sap.DeletedDrafts);
    }

    [Fact]
    public async Task Sale_row_keeps_looking_in_invoices()
    {
        await AddRequestAsync(SapRequestDocumentType.SalesInvoice);
        _sap.DraftByReference = Document(DraftEntry);
        _sap.CreditMemoDraftByReference = Document(777);

        await Cleaner().ExecuteAsync(CancellationToken.None);

        Assert.Equal([DraftEntry], _sap.DeletedDrafts);
        Assert.Equal(1, _sap.InvoiceLookups);
        Assert.Equal(0, _sap.CreditMemoLookups);
        Assert.Equal(SapRequestDocumentType.SalesInvoice,
            Assert.Single(await RequestsAsync(), r => r.Operation == SapRequestOperation.DeleteDraft).DocumentType);
    }
}
