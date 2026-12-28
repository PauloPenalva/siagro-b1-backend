using System.Data;
using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>
/// GAC-1226 A2: cópia incremental das NF-e recebidas do add-on fiscal para RECEIVED_DFES, com a fonte em memória. Cada
/// rodada usa um contexto novo sobre o mesmo banco, como o escopo do job.
/// </summary>
public class SapReceivedDocumentSyncServiceTests
{
    private const string SapDatabase = "SBO_X";
    private const int Company = 7;
    private const string BranchTaxId = "11222333000181";
    private const string CancelledWarning = "A NF-e foi cancelada na SEFAZ pelo emitente. Cancele o documento de entrada.";
    private static readonly DateTime Start = new(2026, 12, 1);
    private static readonly SyncResult Nothing = new(0, 0, 0, null);

    private readonly string _database = Guid.NewGuid().ToString();
    private readonly FakeSapReceivedDocumentSource _source = new();
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero));

    private readonly FakeSapReceivedDocumentSyncLock _lock = new();
    private readonly TestLogger<SapReceivedDocumentSyncService> _logger = new();
    private readonly TestLogger<SapAddonFailureTranslatingSource> _sourceLogger = new();

    private sealed record SyncResult(int New, int Updated, int Skipped, string? Error, string? Message = null);

    public SapReceivedDocumentSyncServiceTests()
    {
        using var context = Context();
        context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", ShortName = "MATRIZ", TaxId = BranchTaxId });
        context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, FiscalCoverageStartDate = Start, PurchaseCoverageEnabled = true,
            PurchaseCoverageStartDate = Start,
        });
        context.SaveChanges();
        _source.Companies[SapDatabase] = [Company];
    }

    // ---------- montagem ----------

    private AppDbContext Context() => new(TestDb.Options(_database));

    private async Task<SyncResult> RunAsync(string erp = "SAPB1", string company = "0001", bool withSource = true,
        string? sapDatabase = SapDatabase, bool now = false, IInterceptor? interceptor = null)
    {
        // A trava de filial inativa faz parte do contexto de produção.
        var db = TestDb.CreateUnitOfWork(_database, interceptor ?? new InactiveBranchGuardInterceptor());
        var configuration = TestConfiguration.Erp(erp);
        var gate = new NfeIssuanceGate(db, configuration, new FakeCompanyContext(company), new FakeCompanyCatalog());
        var service = new SapReceivedDocumentSyncService(db.Context, configuration, gate, _clock,
            _logger, _lock,
            // Como em produção: a falha do add-on chega traduzida.
            withSource ? new SapAddonFailureTranslatingSource(_source, _sourceLogger) : null,
            new SapServiceLayerOptions(null, null, null, null, false, sapDatabase));

        var result = now ? await service.ExecuteNowAsync() : await service.ExecuteAsync();
        return new SyncResult(result.NewDocuments, result.UpdatedDocuments, result.Skipped, result.Error, result.Message);
    }

    private static string Key(long number, int series = 1) => $"3526121234567800019955{series:000}{number:000000000}1000000019";

    private static byte[] Xml(string? recipientTaxId) => Encoding.UTF8.GetBytes(
        "<nfeProc xmlns=\"http://www.portalfiscal.inf.br/nfe\"><NFe><infNFe Id=\"NFe" + Key(1) + "\">"
        + (recipientTaxId is null ? string.Empty : $"<dest><CNPJ>{recipientTaxId}</CNPJ></dest>")
        + "</infNFe></NFe></nfeProc>");

    private static SapReceivedDocumentRow Document(long id, int company = Company, int? status = 1, string? key = null,
        DateTime? addedAt = null) => new(
        id, key ?? Key(id), company, status, addedAt ?? new DateTime(2026, 12, 10), new DateTime(2026, 12, 9, 8, 30, 0),
        "12.345.678/0001-99", "FORNECEDOR LTDA", "F0001", 60_000m, "5102", "VENDA", 18, null, false, null, null, SapAddonReceivedCodes.XmlTypeNfe);

    private const int Summary = SapAddonReceivedCodes.XmlTypeNfeSummary;

    /// <summary>Semeia o documento com o XML dele (destinatário = a filial).</summary>
    private SapReceivedDocumentRow Add(SapReceivedDocumentRow document, string? recipientTaxId = BranchTaxId)
    {
        _source.Documents.Add(document);
        _source.Xmls[document.Id] = Xml(recipientTaxId);
        return document;
    }

    private void Change(long id, Func<SapReceivedDocumentRow, SapReceivedDocumentRow> change)
    {
        var index = _source.Documents.FindIndex(d => d.Id == id);
        _source.Documents[index] = change(_source.Documents[index]);
    }

    private void AddHistory(long id, long documentId, int status) =>
        _source.StatusHistory.Add(new SapReceivedStatusRow(id, documentId, status, new DateTime(2026, 12, 11)));

    private void AddConfirmation(long id, long documentId, DateTime? at = null, int eventId = 2, int status = 13) =>
        _source.Events.Add(new SapReceivedEventRow(id, documentId, eventId, status, at ?? new DateTime(2026, 12, 12, 9, 0, 0)));

    private async Task<List<ReceivedDfe>> RowsAsync()
    {
        await using var context = Context();
        return await context.ReceivedDfes.AsNoTracking().OrderBy(x => x.AddonDocumentId).ToListAsync();
    }

    private async Task<SapReceivedDocumentSyncState?> StateAsync()
    {
        await using var context = Context();
        return await context.SapReceivedDocumentSyncStates.AsNoTracking().SingleOrDefaultAsync();
    }

    private async Task SeedAsync(params object[] entities)
    {
        await using var context = Context();
        context.AddRange(entities);
        await context.SaveChangesAsync();
    }

    private async Task EditRowAsync(long addonId, Action<ReceivedDfe> edit)
    {
        await using var context = Context();
        edit(await context.ReceivedDfes.SingleAsync(x => x.AddonDocumentId == addonId));
        await context.SaveChangesAsync();
    }

    // ---------- documentos ----------

    [Fact]
    public async Task Copies_nfe_headers_of_the_sap_company_and_resolves_branch_from_one_xml_per_addon_company()
    {
        await SeedAsync(new Branch { Code = "02", BranchName = "FILIAL", ShortName = "FILIAL", TaxId = "11.222.333/0002-62" });
        _source.Companies[SapDatabase] = [Company, 8];
        Add(Document(1) with { DocEntry = 900, SapPostedAt = new DateTime(2026, 12, 11, 7, 0, 0), SapPostedBy = "fiscal" });
        Add(Document(2));
        Add(Document(3, company: 8), "11222333000262");
        Add(Document(4, company: 8), "11222333000262");

        Assert.Equal(new SyncResult(4, 0, 0, null), await RunAsync());

        Assert.Equal(2, _source.XmlCalls);
        var rows = await RowsAsync();
        Assert.Equal(["01", "01", "02", "02"], rows.Select(r => r.BranchCode));
        var row = rows[0];
        Assert.Equal(Key(1), row.AccessKey);
        Assert.Equal(ReceivedDfeSource.SapAddon, row.Source);
        Assert.Equal(0, row.Nsu);
        Assert.Equal(1, row.AddonDocumentId);
        Assert.Equal(1, row.AddonStatusId);
        Assert.Equal("12345678000199", row.IssuerTaxId);
        Assert.Equal("FORNECEDOR LTDA", row.IssuerName);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 8, 30, 0, TimeSpan.FromHours(-3)), row.IssueDate);
        Assert.Equal(60_000m, row.TotalValue);
        Assert.Equal("5102", row.Cfop);
        Assert.Equal("VENDA", row.OperationNature);
        Assert.Equal("F0001", row.CardCode);
        Assert.Equal((900, 18, false), (row.SapDocEntry, row.SapDocType, row.SapIsDraft));
        Assert.Equal((new DateTime(2026, 12, 11, 7, 0, 0), "fiscal"), (row.SapPostedAt, row.SapPostedBy));
        Assert.Equal(DfeInvoiceSituation.Authorized, row.Situation);
        Assert.Equal(DfeManifestationStatus.None, row.ManifestationStatus);

        await using var context = Context();
        var companies = await context.SapAddonCompanies.AsNoTracking().OrderBy(x => x.CompanyId).ToListAsync();
        Assert.Equal([(7, BranchTaxId, "01"), (8, "11222333000262", "02")],
            companies.Select(c => (c.CompanyId, c.RecipientTaxId!, c.BranchCode!)));

        var state = await StateAsync();
        Assert.Equal((4L, Start), (state!.LastDocumentId, state.StartDate));
        Assert.NotNull(state.LastRunAt);
        Assert.Equal(state.LastRunAt, state.LastSuccessAt);
        Assert.Null(state.LastError);

        // Rodada seguinte: a filial já está resolvida, nenhum XML é lido.
        Add(Document(5));
        Assert.Equal(1, (await RunAsync()).New);
        Assert.Equal(2, _source.XmlCalls);
    }

    [Fact]
    public async Task Company_without_matching_branch_is_skipped_and_retried_next_run()
    {
        Add(Document(1), "99888777000166");

        Assert.Equal(new SyncResult(0, 0, 1, null), await RunAsync());
        Assert.Empty(await RowsAsync());

        await SeedAsync(new Branch { Code = "03", BranchName = "NOVA", ShortName = "NOVA", TaxId = "99888777000166" });
        Add(Document(2), "99888777000166");

        Assert.Equal(new SyncResult(2, 0, 0, null), await RunAsync());
        Assert.Equal(["03", "03"], (await RowsAsync()).Select(r => r.BranchCode));
    }

    [Fact]
    public async Task Company_resolved_late_rewinds_cursors_and_recovers_skipped_documents()
    {
        _source.Companies[SapDatabase] = [Company, 8];
        Add(Document(1));
        Add(Document(2, company: 8), "99888777000166");
        AddConfirmation(1, 1);
        AddConfirmation(2, 2);
        AddHistory(1, 2, 1);

        Assert.Equal(new SyncResult(1, 0, 1, null), await RunAsync());
        await using (var context = Context())
        {
            var company = await context.SapAddonCompanies.AsNoTracking().SingleAsync(c => c.CompanyId == 8);
            Assert.Equal(("99888777000166", null), (company.RecipientTaxId, company.BranchCode));
        }

        // Cadastrada a filial, nem é preciso chegar documento novo da empresa.
        await SeedAsync(new Branch { Code = "03", BranchName = "NOVA", ShortName = "NOVA", TaxId = "99.888.777/0001-66" });

        Assert.Equal(new SyncResult(1, 0, 0, null), await RunAsync());

        var rows = await RowsAsync();
        Assert.Equal(["01", "03"], rows.Select(r => r.BranchCode));
        Assert.All(rows, r => Assert.Equal(DfeManifestationStatus.Confirmed, r.ManifestationStatus));
        var state = await StateAsync();
        Assert.Equal((2L, 2L, 1L), (state!.LastDocumentId, state.LastEventId, state.LastStatusHistoryId));
        Assert.Equal(Nothing, await RunAsync());
    }

    [Fact]
    public async Task Company_resolved_on_first_sight_does_not_rewind()
    {
        Add(Document(1));
        await RunAsync();
        _source.Companies[SapDatabase] = [Company, 8];
        _source.Documents.Add(Document(2, company: 99));
        Add(Document(3, company: 8));

        // Com volta ao início, o documento 2 (de outro banco) entraria de novo na conta dos pulados.
        await RunAsync();
        Add(Document(4));

        Assert.Equal(new SyncResult(1, 0, 0, null), await RunAsync());
    }

    [Fact]
    public async Task Unresolved_company_tries_up_to_five_xmls_preferring_full_nfe()
    {
        // Os resumos vêm antes e não têm destinatário; das NF-e, só a quinta tem.
        for (var id = 1; id <= 3; id++) Add(Document(id) with { XmlTypeId = Summary }, null);
        for (var id = 4; id <= 7; id++) Add(Document(id), null);
        Add(Document(8));

        Assert.Equal(new SyncResult(8, 0, 0, null), await RunAsync());
        Assert.Equal(5, _source.XmlCalls);
    }

    [Fact]
    public async Task Unresolved_company_stops_at_the_fifth_xml()
    {
        for (var id = 1; id <= 5; id++) Add(Document(id), null);
        Add(Document(6));

        Assert.Equal(new SyncResult(0, 0, 6, null), await RunAsync());
        Assert.Equal(5, _source.XmlCalls);

        // Nenhum XML disse o CNPJ, mas a empresa fica registrada como não resolvida: a próxima leitura boa traz as puladas.
        Add(Document(7));
        Assert.Equal(new SyncResult(7, 0, 0, null), await RunAsync());
    }

    [Theory]
    [InlineData("<lixo")]
    [InlineData("<nfeProc/>")]
    [InlineData(null)]
    public async Task Company_whose_xml_is_unreadable_is_skipped_without_failing_the_run(string? xml)
    {
        _source.Documents.Add(Document(1));
        if (xml is not null) _source.Xmls[1] = Encoding.UTF8.GetBytes(xml);
        _source.Companies[SapDatabase] = [Company, 8];
        Add(Document(2, company: 8));

        Assert.Equal(new SyncResult(1, 0, 1, null), await RunAsync());
        Assert.Equal(2, Assert.Single(await RowsAsync()).AddonDocumentId);

        // Um XML sem destinatário também não resolve; o próximo legível resolve.
        Add(Document(3), null);
        Assert.Equal(1, (await RunAsync()).Skipped);
        Add(Document(4));
        Assert.Equal(new SyncResult(3, 0, 0, null), await RunAsync()); // com as puladas antes
    }

    [Fact]
    public async Task Inactive_branch_is_not_chosen_and_does_not_block_the_run()
    {
        Add(Document(1));
        await RunAsync();
        await using (var context = Context())
        {
            (await context.Branchs.SingleAsync()).Inactive = true;
            await context.SaveChangesAsync();
        }

        Add(Document(2));

        Assert.Equal(new SyncResult(0, 0, 1, null), await RunAsync());
    }

    [Fact]
    public async Task Number_and_series_come_from_the_access_key()
    {
        Add(Document(1, key: Key(123_456_789, series: 1)));
        Add(Document(2, key: Key(42, series: 890)));

        await RunAsync();

        var rows = await RowsAsync();
        Assert.Equal([(123_456_789, "1"), (42, "890")], rows.Select(r => (r.Number!.Value, r.Series!)));
    }

    [Fact]
    public async Task Skips_other_companies_documents_without_branch_and_invalid_keys_and_still_advances_cursor()
    {
        _source.Companies[SapDatabase] = [Company, 8];
        Add(Document(1));
        Add(Document(2, company: 99));
        Add(Document(3, company: 8), "99888777000166");
        Add(Document(4, key: "123"));
        Add(Document(5) with { AccessKey = null });
        Add(Document(6) with { CompanyId = null });

        Assert.Equal(new SyncResult(1, 0, 5, null), await RunAsync());

        Assert.Equal(1, Assert.Single(await RowsAsync()).AddonDocumentId);
        Assert.Equal(6, (await StateAsync())!.LastDocumentId);
        Assert.Equal(2, _source.XmlCalls); // a empresa 99 é de outro banco do SAP: nem o XML é lido
    }

    [Fact]
    public async Task Long_texts_are_cut_to_the_column_size()
    {
        Add(Document(1) with
        {
            IssuerName = new string('N', 400), OperationNature = new string('O', 300), Cfop = new string('5', 12),
            CardCode = new string('C', 80), SapPostedBy = new string('U', 200), IssuerTaxId = new string('1', 40),
            Total = 10.129m,
        });

        await RunAsync();

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((200, 200, 10, 15, 100, 14), (row.IssuerName!.Length, row.OperationNature!.Length, row.Cfop!.Length,
            row.CardCode!.Length, row.SapPostedBy!.Length, row.IssuerTaxId!.Length));
        Assert.Equal(10.13m, row.TotalValue);
    }

    [Fact]
    public async Task Alphanumeric_issuer_key_is_copied()
    {
        // CNPJ alfanumérico (posições 7-20); série e número continuam só dígitos.
        const string key = "35261212ABC34501DE35550070001234561000000019";
        Add(Document(1, key: key) with { IssuerTaxId = "12.ABC.345/01DE-35" });
        Add(Document(2, key: "35261212ABC34501DE3555A070001234561000000019"));
        Add(Document(3, key: "35261212ABC34501DE35550070001234X61000000019"));
        Add(Document(4, key: key.ToLowerInvariant()));

        Assert.Equal(new SyncResult(1, 0, 3, null), await RunAsync());

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((key, "12ABC34501DE35", "7", 123_456), (row.AccessKey, row.IssuerTaxId, row.Series, row.Number));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Total_out_of_range_is_stored_as_null(int sign)
    {
        Add(Document(1) with { Total = sign * 9_999_999_999_999_999.995m });
        Add(Document(2) with { Total = sign * 9_999_999_999_999_999.99m });

        Assert.Equal(new SyncResult(2, 0, 0, null), await RunAsync());

        Assert.Equal([null, sign * 9_999_999_999_999_999.99m], (await RowsAsync()).Select(r => r.TotalValue));
    }

    [Fact]
    public async Task Rereading_a_row_keeps_the_stored_xml()
    {
        Add(Document(1));
        await RunAsync();
        await EditRowAsync(1, r => { r.Xml = "<xml/>"; r.ManifestationProcEventXml = "<evento/>"; });
        Change(1, d => d with { DocEntry = 900 });
        AddConfirmation(1, 1);
        AddHistory(1, 1, 1);

        Assert.Equal(new SyncResult(0, 1, 0, null), await RunAsync());

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((900, "<xml/>", "<evento/>"), (row.SapDocEntry, row.Xml, row.ManifestationProcEventXml));
    }

    [Fact]
    public async Task Second_run_is_idempotent()
    {
        Add(Document(1) with { Total = 10.129m });
        Add(Document(2, status: 8));
        AddConfirmation(1, 1);
        AddHistory(1, 1, 1);
        await RunAsync();
        await using (var context = Context())
        {
            // Relê tudo de novo: o upsert não pode duplicar nem contar como alterado.
            var state = await context.SapReceivedDocumentSyncStates.SingleAsync();
            (state.LastDocumentId, state.LastEventId, state.LastStatusHistoryId) = (0, 0, 0);
            await context.SaveChangesAsync();
        }

        Assert.Equal(Nothing, await RunAsync());

        Assert.Equal(2, (await RowsAsync()).Count);
    }

    [Fact]
    public async Task Same_key_twice_in_the_batch_makes_one_row()
    {
        Add(Document(1) with { XmlTypeId = Summary, DocEntry = 900, SapPostedBy = "fiscal", Cfop = null });
        Add(Document(2, key: Key(1)) with { DocTypeId = null });
        AddConfirmation(1, 1); // confirmação na linha do resumo, que não é a que a cópia guarda

        Assert.Equal(1, (await RunAsync()).New);

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((2L, 900, "fiscal", "5102"), (row.AddonDocumentId, row.SapDocEntry, row.SapPostedBy, row.Cfop));
        Assert.Equal(DfeManifestationStatus.Confirmed, row.ManifestationStatus);
        Assert.NotNull(row.OperationConfirmedAt);
    }

    [Fact]
    public async Task Cancelled_in_either_document_of_the_same_key_stays_cancelled()
    {
        Add(Document(1, status: 8) with { XmlTypeId = Summary });
        Add(Document(2, key: Key(1)));

        await RunAsync();

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((2L, 1, DfeInvoiceSituation.Cancelled), (row.AddonDocumentId, row.AddonStatusId, row.Situation));
    }

    [Fact]
    public async Task Summary_then_full_row_for_same_key_keeps_confirmation_and_sap_posting()
    {
        Add(Document(1) with { XmlTypeId = Summary, DocEntry = 900, SapPostedBy = "fiscal" });
        AddConfirmation(1, 1);
        await RunAsync();
        var confirmedAt = Assert.Single(await RowsAsync()).OperationConfirmedAt;
        Assert.NotNull(confirmedAt);

        Add(Document(2, key: Key(1)) with { IssuerName = "NOME DO XML" });
        await RunAsync();

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((2L, 900, "fiscal", "NOME DO XML"), (row.AddonDocumentId, row.SapDocEntry, row.SapPostedBy, row.IssuerName));
        Assert.Equal((DfeManifestationStatus.Confirmed, confirmedAt), (row.ManifestationStatus, row.OperationConfirmedAt));

        // Evento atrasado na linha do resumo: relida, ela não toma o lugar da completa nem apaga o que é dela.
        Change(1, d => d with { DocEntry = null, IssuerName = "NOME DO RESUMO", StatusId = 3 });
        AddConfirmation(2, 1);
        Assert.Equal(Nothing, await RunAsync());
        row = Assert.Single(await RowsAsync());
        Assert.Equal((2L, 900, "NOME DO XML", 1), (row.AddonDocumentId, row.SapDocEntry, row.IssuerName, row.AddonStatusId));
    }

    [Fact]
    public async Task Second_run_with_the_same_key_twice_is_idempotent_too()
    {
        Add(Document(1) with { XmlTypeId = Summary, DocEntry = 900 });
        Add(Document(2, key: Key(1)));
        await RunAsync();
        await using (var context = Context())
        {
            (await context.SapReceivedDocumentSyncStates.SingleAsync()).LastDocumentId = 0;
            await context.SaveChangesAsync();
        }

        Assert.Equal(Nothing, await RunAsync());
        Assert.Equal(900, Assert.Single(await RowsAsync()).SapDocEntry);
    }

    [Fact]
    public async Task Summary_rows_are_copied_and_confirmed_by_event()
    {
        Add(Document(1));
        Add(Document(2) with { XmlTypeId = Summary }, null);
        AddConfirmation(1, 2);

        Assert.Equal(new SyncResult(2, 0, 0, null), await RunAsync());

        Assert.Equal([DfeManifestationStatus.None, DfeManifestationStatus.Confirmed],
            (await RowsAsync()).Select(r => r.ManifestationStatus));
    }

    [Fact]
    public async Task Confirmation_event_for_document_missing_from_the_copy_fetches_it_whatever_its_id()
    {
        Add(Document(1, addedAt: new DateTime(2026, 11, 20))); // antes da data de início: o cursor começa depois dele
        Add(Document(2));
        AddConfirmation(1, 1);
        AddConfirmation(2, 2);

        Assert.Equal(new SyncResult(2, 0, 0, null), await RunAsync());

        var rows = await RowsAsync();
        Assert.Equal([1L, 2L], rows.Select(r => r.AddonDocumentId!.Value));
        Assert.All(rows, r => Assert.Equal(DfeManifestationStatus.Confirmed, r.ManifestationStatus));
        Assert.Equal(2, (await StateAsync())!.LastDocumentId);
    }

    /// <summary>A empresa só aparece pelo evento de um documento antigo e já tinha sido vista sem filial.</summary>
    [Fact]
    public async Task Company_resolved_by_an_event_document_rewinds_without_losing_the_event()
    {
        await SeedAsync(new SapAddonCompany { CompanyId = Company });
        Add(Document(1, addedAt: new DateTime(2026, 11, 20)));
        AddConfirmation(1, 1);

        // A volta dos cursores e a releitura cabem na mesma rodada.
        await RunAsync();

        Assert.Equal(DfeManifestationStatus.Confirmed, Assert.Single(await RowsAsync()).ManifestationStatus);
        Assert.Equal(1, (await StateAsync())!.LastEventId);
    }

    [Fact]
    public async Task Never_touches_sefaz_rows()
    {
        await SeedAsync(new ReceivedDfe { BranchCode = "01", AccessKey = Key(1), Nsu = 55, IssuerName = "SEFAZ" });
        Add(Document(1, status: 8));
        AddConfirmation(1, 1);
        AddHistory(1, 1, 8);

        Assert.Equal(new SyncResult(0, 0, 1, null), await RunAsync());

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((ReceivedDfeSource.Sefaz, 55L, "SEFAZ"), (row.Source, row.Nsu, row.IssuerName));
        Assert.Null(row.AddonDocumentId);
        Assert.Equal((DfeInvoiceSituation.Authorized, DfeManifestationStatus.None), (row.Situation, row.ManifestationStatus));
    }

    // ---------- documento de entrada anterior à cópia ----------

    private static PurchaseInvoice Entry(int rowId, string? key, InvoiceStatus status = InvoiceStatus.Confirmed,
        string branchCode = "01") => new()
    {
        Key = Guid.NewGuid(), RowId = rowId, BranchCode = branchCode, CardCode = "F0001", ChaveNFe = key, InvoiceStatus = status,
    };

    [Fact]
    public async Task Row_copied_after_the_document_exists_is_linked_and_gets_its_coverage_in_the_same_run()
    {
        var invoice = Entry(10, Key(1));
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = invoice.Key, ItemCode = "SOJA", ItemName = "SOJA", UnitOfMeasureCode = "KG",
            Quantity = 100m, UnitPrice = 1m,
        };
        await SeedAsync(invoice, line, new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key, Quantity = 100m,
            Status = FiscalCoverageStatus.Active, CreatedBy = "t",
        }, Entry(11, Key(2), InvoiceStatus.Pending));
        Add(Document(1));
        Add(Document(2));
        Add(Document(3));

        Assert.Equal(new SyncResult(3, 0, 0, null), await RunAsync());

        var rows = await RowsAsync();
        Assert.Equal([10, 11, null], rows.Select(r => r.PurchaseInvoiceDocEntry));
        Assert.Equal(ReceivedDfeCoverageSituation.Complete, rows[0].CoverageSituation);
    }

    [Fact]
    public async Task Row_already_copied_without_entry_is_linked_when_the_document_is_read_again()
    {
        Add(Document(1));
        await RunAsync();
        await SeedAsync(Entry(10, Key(1)));
        // O completo chega depois do resumo, com a mesma chave.
        Add(Document(2, key: Key(1)));

        await RunAsync();

        Assert.Equal(10, Assert.Single(await RowsAsync()).PurchaseInvoiceDocEntry);
    }

    [Fact]
    public async Task Cancelled_document_and_document_of_another_branch_are_not_linked()
    {
        await SeedAsync(Entry(10, Key(1), InvoiceStatus.Cancelled), Entry(11, Key(2), branchCode: "02"));
        Add(Document(1));
        Add(Document(2));

        await RunAsync();

        Assert.All(await RowsAsync(), r => Assert.Null(r.PurchaseInvoiceDocEntry));
    }

    [Fact]
    public async Task Row_already_linked_keeps_its_document()
    {
        Add(Document(1));
        await RunAsync();
        await EditRowAsync(1, r => r.PurchaseInvoiceDocEntry = 99);
        await SeedAsync(Entry(10, Key(1)));
        Add(Document(2, key: Key(1)));

        await RunAsync();

        Assert.Equal(99, Assert.Single(await RowsAsync()).PurchaseInvoiceDocEntry);
    }

    [Fact]
    public async Task Sefaz_row_is_not_linked_by_the_copy()
    {
        await SeedAsync(new ReceivedDfe { BranchCode = "01", AccessKey = Key(1), Nsu = 55 }, Entry(10, Key(1)));
        Add(Document(1));

        await RunAsync();

        Assert.Null(Assert.Single(await RowsAsync()).PurchaseInvoiceDocEntry);
    }

    /// <summary>O documento já existia quando a NF-e chegou cancelada: ele recebe o aviso como os outros.</summary>
    [Fact]
    public async Task Document_linked_by_the_copy_is_warned_when_the_note_comes_cancelled()
    {
        await SeedAsync(Entry(10, Key(1)));
        Add(Document(1, status: 8));

        await RunAsync();

        await using var context = Context();
        Assert.Equal(CancelledWarning, (await context.PurchaseInvoices.AsNoTracking().SingleAsync()).SapPendingReason);
    }

    // ---------- papel na entrega futura (GAC-1226 parte B) ----------

    /// <summary>Venda comum, com ou sem documento de entrada: sem papel.</summary>
    [Fact]
    public async Task Ordinary_note_is_copied_without_a_future_delivery_role()
    {
        await SeedAsync(Entry(10, Key(1)));
        Add(Document(1));
        Add(Document(2));

        await RunAsync();

        Assert.Equal([(10, PurchaseFutureDeliveryRole.None), (null, PurchaseFutureDeliveryRole.None)],
            (await RowsAsync()).Select(r => (r.PurchaseInvoiceDocEntry, r.FutureDeliveryRole)));
    }

    /// <summary>O CFOP da caixa é o de saída do fornecedor; o de entrada e a lista de CFOPs não dizem o papel.</summary>
    [Theory]
    [InlineData("5922", PurchaseFutureDeliveryRole.Mother)]
    [InlineData(" 6922 ", PurchaseFutureDeliveryRole.Mother)]
    [InlineData("5117", PurchaseFutureDeliveryRole.Remittance)]
    [InlineData("6116", PurchaseFutureDeliveryRole.Remittance)]
    [InlineData("1922", PurchaseFutureDeliveryRole.None)]
    [InlineData("5922,5102", PurchaseFutureDeliveryRole.None)]
    [InlineData(null, PurchaseFutureDeliveryRole.None)]
    public async Task Copied_row_takes_the_role_from_the_supplier_cfop(string? cfop, PurchaseFutureDeliveryRole role)
    {
        Add(Document(1) with { Cfop = cfop });

        await RunAsync();

        Assert.Equal(role, Assert.Single(await RowsAsync()).FutureDeliveryRole);
        Assert.Equal(Nothing, await RunAsync()); // nada a regravar
    }

    [Fact]
    public async Task Row_without_entry_copied_before_gets_the_role_when_read_again()
    {
        Add(Document(1) with { Cfop = "5922" });
        await RunAsync();
        await EditRowAsync(1, r => r.FutureDeliveryRole = PurchaseFutureDeliveryRole.None);

        Assert.Equal(1, (await RunAsync()).Updated);

        Assert.Equal(PurchaseFutureDeliveryRole.Mother, Assert.Single(await RowsAsync()).FutureDeliveryRole);
    }

    /// <summary>Com documento de entrada vale o papel dele, desde a cópia e depois de ele mudar; o CFOP não volta a mandar.</summary>
    [Fact]
    public async Task Role_of_the_entered_document_overrides_the_cfop_and_follows_it()
    {
        var invoice = Entry(10, Key(1));
        await SeedAsync(invoice);
        Add(Document(1) with { Cfop = "5922" });

        await RunAsync();
        Assert.Equal((10, PurchaseFutureDeliveryRole.None), await RoleAsync());

        await using (var context = Context())
        {
            (await context.PurchaseInvoices.SingleAsync()).FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
            await context.SaveChangesAsync();
        }

        await RunAsync();
        Assert.Equal((10, PurchaseFutureDeliveryRole.Remittance), await RoleAsync());

        AddHistory(1, 1, 1); // relê o documento no add-on
        await RunAsync();
        Assert.Equal((10, PurchaseFutureDeliveryRole.Remittance), await RoleAsync());

        async Task<(int?, PurchaseFutureDeliveryRole)> RoleAsync()
        {
            var row = Assert.Single(await RowsAsync());
            return (row.PurchaseInvoiceDocEntry, row.FutureDeliveryRole);
        }
    }

    /// <summary>O papel já vai junto com o vínculo, sem esperar o recálculo da caixa (que tem prazo no "Atualizar agora").</summary>
    [Fact]
    public async Task Linking_an_existing_document_brings_its_role()
    {
        var invoice = Entry(10, Key(1));
        invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
        await SeedAsync(invoice);
        var row = new ReceivedDfe { BranchCode = "01", AccessKey = Key(1), FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother };
        await using var context = Context();

        await PurchaseInvoiceReceivedDfeLink.LinkExistingAsync(context, [row]);

        Assert.Equal((10, PurchaseFutureDeliveryRole.Remittance), (row.PurchaseInvoiceDocEntry, row.FutureDeliveryRole));
    }

    // ---------- eventos e histórico ----------

    [Fact]
    public async Task Confirmation_event_marks_row_confirmed()
    {
        Add(Document(1));
        Add(Document(2));
        Add(Document(3));
        AddConfirmation(1, 1, new DateTime(2026, 12, 12, 9, 0, 0));
        AddConfirmation(2, 2, eventId: 1);
        AddConfirmation(3, 3, status: 12);

        Assert.Equal(new SyncResult(3, 0, 0, null), await RunAsync());

        var rows = await RowsAsync();
        Assert.Equal(DfeManifestationStatus.Confirmed, rows[0].ManifestationStatus);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.FromHours(-3)), rows[0].OperationConfirmedAt);
        Assert.All(rows.Skip(1), r => Assert.Equal(DfeManifestationStatus.None, r.ManifestationStatus));
        Assert.Equal(3, (await StateAsync())!.LastEventId);
    }

    [Fact]
    public async Task Confirmation_in_a_later_run_counts_as_an_update_and_survives_a_header_reread()
    {
        Add(Document(1));
        await RunAsync();
        AddConfirmation(1, 1);

        Assert.Equal(new SyncResult(0, 1, 0, null), await RunAsync());

        Change(1, d => d with { StatusId = 3 });
        AddHistory(1, 1, 3);
        await RunAsync();
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((3, DfeManifestationStatus.Confirmed), (row.AddonStatusId, row.ManifestationStatus));
    }

    /// <summary>O add-on não tem o documento, ele não é NF-e, ou é de empresa de outro banco do SAP.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(12, Company)]
    [InlineData(6, 99)]
    public async Task Event_for_unknown_document_is_ignored(int? xmlType, int? company)
    {
        Add(Document(10));
        if (company is { } id)
            _source.Documents.Add(Document(5, id, addedAt: new DateTime(2026, 11, 20)) with { XmlTypeId = xmlType });
        AddConfirmation(1, 5);

        Assert.Equal(new SyncResult(1, 0, 0, null), await RunAsync());

        Assert.Equal(DfeManifestationStatus.None, Assert.Single(await RowsAsync()).ManifestationStatus);
        Assert.Equal(1, (await StateAsync())!.LastEventId);
    }

    /// <summary>
    /// O documento chega ao add-on, já confirmado, entre o fim da leitura dos documentos e a leitura dos eventos: o evento
    /// não pode ser descartado, ou a NF nunca apareceria na caixa.
    /// </summary>
    [Fact]
    public async Task Confirmation_of_a_document_newer_than_the_document_cursor_copies_the_document()
    {
        Add(Document(1));
        await RunAsync();
        // Reproduz a corrida: o cursor de documentos ainda está no 1 quando o evento do 2 é lido.
        var late = Document(2);
        _source.Xmls[2] = Xml(BranchTaxId);
        _source.Events.Add(new SapReceivedEventRow(1, 2, 2, 13, new DateTime(2026, 12, 12)));
        var racing = new RacingSource(_source, () => _source.Documents.Add(late));

        var db = TestDb.CreateUnitOfWork(_database);
        var configuration = TestConfiguration.Erp("SAPB1");
        var result = await new SapReceivedDocumentSyncService(db.Context, configuration,
            new NfeIssuanceGate(db, configuration, new FakeCompanyContext(), new FakeCompanyCatalog()), _clock,
            NullLogger<SapReceivedDocumentSyncService>.Instance, _lock, racing,
            new SapServiceLayerOptions(null, null, null, null, false, SapDatabase)).ExecuteAsync();

        Assert.Equal((1, null), (result.NewDocuments, result.Error));
        Assert.Equal(DfeManifestationStatus.Confirmed, (await RowsAsync())[1].ManifestationStatus);
        Assert.Equal(1, (await StateAsync())!.LastDocumentId); // o cursor só anda pela leitura dos documentos

        Assert.Equal(Nothing, await RunAsync());
    }

    /// <summary>Fonte em que algo acontece no add-on logo antes da leitura dos eventos.</summary>
    private sealed class RacingSource(FakeSapReceivedDocumentSource inner, Action beforeEvents) : ISapReceivedDocumentSource
    {
        public bool IsAvailable => true;
        public Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct) => inner.CompanyIdsAsync(sapDatabase, ct);
        public Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct) => inner.FirstDocumentIdSinceAsync(startDate, ct);
        public Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct) => inner.FirstEventIdSinceAsync(startDate, ct);
        public Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct) => inner.FirstStatusHistoryIdSinceAsync(startDate, ct);
        public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct) => inner.DocumentsAfterAsync(afterId, take, ct);

        public Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct)
        {
            beforeEvents();
            return inner.EventsAfterAsync(afterId, take, ct);
        }

        public Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take, CancellationToken ct) => inner.StatusHistoryAfterAsync(afterId, take, ct);
        public Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct) => inner.DocumentsByIdAsync(ids, ct);
        public Task<byte[]?> XmlAsync(long id, CancellationToken ct) => inner.XmlAsync(id, ct);
    }

    /// <summary>Com acúmulo, uma rodada só lê tudo: documentos, eventos e histórico.</summary>
    [Fact]
    public async Task One_run_drains_the_whole_backlog()
    {
        Add(Document(1));
        for (var id = 2; id <= 10_600; id++) _source.Documents.Add(Document(id, company: 99));
        for (var id = 1; id <= 10_600; id++) AddHistory(id, 99_999, 1);
        for (var id = 1; id < 10_600; id++) AddConfirmation(id, 99_999, eventId: 1);
        AddConfirmation(10_600, 1);

        await RunAsync();

        var state = await StateAsync();
        Assert.Equal((10_600L, 10_600L, 10_600L), (state!.LastDocumentId, state.LastEventId, state.LastStatusHistoryId));
        Assert.Equal(DfeManifestationStatus.Confirmed, Assert.Single(await RowsAsync()).ManifestationStatus);
    }

    /// <summary>Parada pelo tempo no meio dos eventos: o histórico espera, a rodada termina bem e a seguinte continua.</summary>
    [Fact]
    public async Task Run_out_of_time_in_the_events_resumes_from_the_saved_cursor()
    {
        Add(Document(1));
        for (var id = 1; id < 1_200; id++) AddConfirmation(id, 99_999, eventId: 1);
        AddConfirmation(1_200, 1);
        AddHistory(1, 1, 1);
        _source.OnRead = name => { if (name == nameof(_source.EventsAfterAsync)) _clock.Advance(TimeSpan.FromMinutes(2)); };

        Assert.Null((await RunAsync()).Error);

        var state = await StateAsync();
        Assert.Equal((1_000L, 0L), (state!.LastEventId, state.LastStatusHistoryId));
        Assert.NotNull(state.LastSuccessAt);

        await RunAsync();
        state = await StateAsync();
        Assert.Equal((1_200L, 1L), (state!.LastEventId, state.LastStatusHistoryId));
        Assert.Equal(DfeManifestationStatus.Confirmed, Assert.Single(await RowsAsync()).ManifestationStatus);
    }

    /// <summary>"Atualizar agora" responde antes do limite de 100 s do Gateway: tempo menor que o do job.</summary>
    [Fact]
    public async Task On_demand_run_has_a_shorter_time_budget()
    {
        for (var id = 1; id <= 5_000; id++) _source.Documents.Add(Document(id, company: 99));
        _source.OnRead = name => { if (name == nameof(_source.DocumentsAfterAsync)) _clock.Advance(TimeSpan.FromSeconds(20)); };

        await RunAsync(now: true);

        Assert.Equal(1_500, (await StateAsync())!.LastDocumentId);
    }

    [Fact]
    public async Task Events_wait_until_documents_are_drained()
    {
        // 12 s por leitura de documentos: o tempo da rodada (4 min) acaba no 20º lote.
        _source.OnRead = name => { if (name == nameof(_source.DocumentsAfterAsync)) _clock.Advance(TimeSpan.FromSeconds(12)); };
        // 21 lotes de 500, quase tudo de outro banco do SAP (pulado): só o avanço dos cursores interessa.
        Add(Document(1));
        for (var id = 2; id <= 10_500; id++) _source.Documents.Add(Document(id, company: 99));
        AddConfirmation(1, 1);
        AddHistory(1, 1, 1);

        await RunAsync();

        var state = await StateAsync();
        Assert.Equal((10_000L, 0L, 0L), (state!.LastDocumentId, state.LastEventId, state.LastStatusHistoryId));
        Assert.Equal(DfeManifestationStatus.None, Assert.Single(await RowsAsync()).ManifestationStatus);

        await RunAsync();

        state = await StateAsync();
        Assert.Equal((10_500L, 1L, 1L), (state!.LastDocumentId, state.LastEventId, state.LastStatusHistoryId));
        Assert.Equal(DfeManifestationStatus.Confirmed, Assert.Single(await RowsAsync()).ManifestationStatus);
    }

    [Fact]
    public async Task Status_history_updates_sap_doc_entry_and_draft_flag()
    {
        Add(Document(1));
        await RunAsync();
        // Com entrada, a releitura em rodízio não alcança a linha: só o histórico atualiza.
        await EditRowAsync(1, r => r.PurchaseInvoiceDocEntry = 10);
        Change(1, d => d with { StatusId = 6, DocEntry = 900, IsDraft = true });
        AddHistory(1, 1, 6);

        Assert.Equal(new SyncResult(0, 1, 0, null), await RunAsync());

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((900, true, 6), (row.SapDocEntry, row.SapIsDraft, row.AddonStatusId));

        // A nota sai do SAP: a cópia acompanha.
        Change(1, d => d with { StatusId = 1, DocEntry = null, IsDraft = false });
        AddHistory(2, 1, 1);
        await RunAsync();
        row = Assert.Single(await RowsAsync());
        Assert.Equal((null, false), (row.SapDocEntry, row.SapIsDraft));
        Assert.Equal(2, (await StateAsync())!.LastStatusHistoryId);
    }

    [Theory]
    [InlineData(InvoiceStatus.Confirmed, true)]
    [InlineData(InvoiceStatus.Pending, true)]
    [InlineData(InvoiceStatus.Cancelled, false)]
    public async Task Cancelled_at_sefaz_marks_row_and_warns_the_entered_document_without_cancelling_it(InvoiceStatus status, bool warns)
    {
        Add(Document(1));
        await RunAsync();
        await SeedAsync(new PurchaseInvoice
            { Key = Guid.NewGuid(), RowId = 10, BranchCode = "01", CardCode = "F0001", InvoiceStatus = status });
        await EditRowAsync(1, r => r.PurchaseInvoiceDocEntry = 10);
        Change(1, d => d with { StatusId = 8 });
        AddHistory(1, 1, 8);

        Assert.Equal(new SyncResult(0, 1, 0, null), await RunAsync());

        Assert.Equal(DfeInvoiceSituation.Cancelled, Assert.Single(await RowsAsync()).Situation);
        await using (var context = Context())
        {
            var invoice = await context.PurchaseInvoices.AsNoTracking().SingleAsync();
            Assert.Equal(status, invoice.InvoiceStatus);
            Assert.Equal(warns ? CancelledWarning : null, invoice.SapPendingReason);
            Assert.Equal(warns, invoice.SapPendingAt is not null);
        }

        // Situação que volta não desfaz o cancelamento.
        Change(1, d => d with { StatusId = 1 });
        AddHistory(2, 1, 1);
        await RunAsync();
        var row = Assert.Single(await RowsAsync());
        Assert.Equal((DfeInvoiceSituation.Cancelled, 1), (row.Situation, row.AddonStatusId));
    }

    // ---------- releitura em rodízio ----------

    [Fact]
    public async Task Recheck_picks_up_a_note_posted_without_status_history()
    {
        Add(Document(1));
        await RunAsync();
        Change(1, d => d with { DocEntry = 900, SapPostedBy = "fiscal" });

        Assert.Equal(new SyncResult(0, 1, 0, null), await RunAsync());

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((900, "fiscal"), (row.SapDocEntry, row.SapPostedBy));
    }

    [Fact]
    public async Task Recheck_rotates_and_wraps_around()
    {
        for (var id = 1; id <= 2_001; id++) _source.Documents.Add(Document(id));
        _source.Xmls[1] = Xml(BranchTaxId);

        await RunAsync();
        Assert.Equal(2_000, (await StateAsync())!.RecheckCursor);

        // As duas pontas mudam: a rodada seguinte só alcança a última e volta ao começo.
        Change(1, d => d with { DocEntry = 901 });
        Change(2_001, d => d with { DocEntry = 902 });
        Assert.Equal(1, (await RunAsync()).Updated);
        Assert.Equal(0, (await StateAsync())!.RecheckCursor);
        Assert.Equal((null, 902), ((await RowsAsync())[0].SapDocEntry, (await RowsAsync())[^1].SapDocEntry));

        Assert.Equal(1, (await RunAsync()).Updated);
        Assert.Equal(901, (await RowsAsync())[0].SapDocEntry);
    }

    [Fact]
    public async Task Recheck_skips_entered_cancelled_and_posted_rows()
    {
        Add(Document(1));
        Add(Document(2, status: 8));
        Add(Document(3) with { DocEntry = 900 });
        Add(Document(4) with { DocEntry = 901, IsDraft = true });
        await RunAsync();
        await EditRowAsync(1, r => r.PurchaseInvoiceDocEntry = 10);
        for (var id = 1; id <= 4; id++) Change(id, d => d with { DocEntry = 999, IsDraft = false });

        Assert.Equal(new SyncResult(0, 1, 0, null), await RunAsync());

        Assert.Equal([null, null, 900, 999], (await RowsAsync()).Select(r => r.SapDocEntry));
    }

    /// <summary>A releitura para quando acaba o tempo da rodada, grava o que leu e a seguinte continua dali.</summary>
    [Fact]
    public async Task Recheck_stops_at_the_time_budget_and_resumes_from_its_cursor()
    {
        for (var id = 1; id <= 1_200; id++) _source.Documents.Add(Document(id));
        _source.Xmls[1] = Xml(BranchTaxId);
        await RunAsync();
        for (var id = 1; id <= 1_200; id++) Change(id, d => d with { DocEntry = (int)d.Id, IsDraft = true });
        _source.OnRead = name => { if (name == nameof(_source.DocumentsByIdAsync)) _clock.Advance(TimeSpan.FromSeconds(40)); };

        Assert.Equal(new SyncResult(0, 1_000, 0, null), await RunAsync(now: true));
        Assert.Equal(1_000, (await StateAsync())!.RecheckCursor);

        Assert.Equal(new SyncResult(0, 200, 0, null), await RunAsync(now: true));
        Assert.Equal(0, (await StateAsync())!.RecheckCursor);
    }

    [Fact]
    public async Task Recheck_is_skipped_without_moving_the_cursor_when_the_time_is_over()
    {
        Add(Document(1));
        await RunAsync();
        Change(1, d => d with { DocEntry = 900 });
        _source.OnRead = name => { if (name == nameof(_source.DocumentsAfterAsync)) _clock.Advance(TimeSpan.FromMinutes(5)); };

        Assert.Equal(Nothing, await RunAsync());
        Assert.Null(Assert.Single(await RowsAsync()).SapDocEntry);

        _source.OnRead = null;
        await RunAsync();
        Assert.Equal(900, Assert.Single(await RowsAsync()).SapDocEntry);
    }

    // ---------- cobertura ----------

    /// <summary>Faz a gravação de cada lote da cobertura demorar.</summary>
    private sealed class SlowCoverageSave(ManualTimeProvider clock, TimeSpan delay) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ReceivedDfe>().Any(e => e.State == EntityState.Modified))
                clock.Advance(delay);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// "Atualizar agora" recalcula das entradas mais novas para as mais antigas e para no tempo dela; a rodada do job não para,
    /// senão as mais antigas ficariam desatualizadas para sempre.
    /// </summary>
    [Fact]
    public async Task On_demand_coverage_refresh_stops_at_the_budget_and_the_job_finishes_it()
    {
        await RunAsync();
        // Situação gravada que não vale mais: nenhuma destas entradas tem vínculo.
        await SeedAsync(Enumerable.Range(1, 1_200).Select(object (id) => new ReceivedDfe
        {
            BranchCode = "01", AccessKey = Key(id), Source = ReceivedDfeSource.SapAddon, AddonDocumentId = id,
            PurchaseInvoiceDocEntry = id, CoverageSituation = ReceivedDfeCoverageSituation.Complete,
        }).ToArray());
        async Task<List<int?>> StaleAsync() => (await RowsAsync())
            .Where(r => r.CoverageSituation == ReceivedDfeCoverageSituation.Complete).Select(r => r.PurchaseInvoiceDocEntry).ToList();

        await RunAsync(now: true, interceptor: new SlowCoverageSave(_clock, TimeSpan.FromSeconds(40)));
        Assert.Equal(Enumerable.Range(1, 200).Select(id => (int?)id), await StaleAsync());

        await EditRowAsync(1_200, r => r.CoverageSituation = ReceivedDfeCoverageSituation.Complete);
        await RunAsync(interceptor: new SlowCoverageSave(_clock, TimeSpan.FromMinutes(5)));
        Assert.Empty(await StaleAsync());
    }


    [Fact]
    public async Task Refreshes_the_coverage_situation_of_entered_rows()
    {
        Add(Document(1));
        await RunAsync();
        var invoice = new PurchaseInvoice { Key = Guid.NewGuid(), RowId = 10, BranchCode = "01", CardCode = "F0001" };
        var line = new PurchaseInvoiceItem
        {
            Key = Guid.NewGuid(), PurchaseInvoiceKey = invoice.Key, ItemCode = "SOJA", ItemName = "SOJA", UnitOfMeasureCode = "KG",
            Quantity = 100m, UnitPrice = 1m,
        };
        await SeedAsync(invoice, line, new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key, Quantity = 100m,
            Status = FiscalCoverageStatus.Active, CreatedBy = "t",
        });
        await EditRowAsync(1, r => r.PurchaseInvoiceDocEntry = 10);

        await RunAsync();

        Assert.Equal(ReceivedDfeCoverageSituation.Complete, Assert.Single(await RowsAsync()).CoverageSituation);
    }

    // ---------- estado, chave e falhas ----------

    [Fact]
    public async Task First_run_starts_at_the_start_date()
    {
        Add(Document(1, addedAt: new DateTime(2026, 11, 30)));
        Add(Document(2, addedAt: Start));

        await RunAsync();

        Assert.Equal(2, Assert.Single(await RowsAsync()).AddonDocumentId);
    }

    [Fact]
    public async Task Start_date_change_recomputes_cursors()
    {
        Add(Document(1, addedAt: new DateTime(2026, 11, 20)));
        Add(Document(2));
        _source.Events.Add(new SapReceivedEventRow(1, 1, 2, 13, new DateTime(2026, 11, 21)));
        AddConfirmation(2, 2);
        _source.StatusHistory.Add(new SapReceivedStatusRow(1, 1, 1, new DateTime(2026, 11, 21)));
        AddHistory(2, 2, 1);
        await RunAsync();
        Assert.Equal(2, Assert.Single(await RowsAsync()).AddonDocumentId);
        await using (var context = Context())
        {
            (await context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageStartDate = new DateTime(2026, 11, 1);
            await context.SaveChangesAsync();
        }

        Assert.Equal(new SyncResult(1, 0, 0, null), await RunAsync());

        var rows = await RowsAsync();
        Assert.Equal([1L, 2L], rows.Select(r => r.AddonDocumentId!.Value));
        Assert.All(rows, r => Assert.Equal(DfeManifestationStatus.Confirmed, r.ManifestationStatus));
        var state = await StateAsync();
        Assert.Equal((2L, 2L, 2L, new DateTime(2026, 11, 1)),
            (state!.LastDocumentId, state.LastEventId, state.LastStatusHistoryId, state.StartDate));
    }

    [Fact]
    public async Task Empty_addon_tables_leave_the_cursors_at_zero()
    {
        Assert.Equal(Nothing, await RunAsync());

        var state = await StateAsync();
        Assert.Equal((0L, 0L, 0L, 0L), (state!.LastDocumentId, state.LastEventId, state.LastStatusHistoryId, state.RecheckCursor));
    }

    [Fact]
    public async Task Does_nothing_with_the_key_off()
    {
        Add(Document(1));
        await using (var context = Context())
        {
            (await context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
            await context.SaveChangesAsync();
        }

        await AssertUntouchedAsync(await RunAsync());
    }

    [Fact]
    public async Task Does_nothing_in_standalone()
    {
        Add(Document(1));

        await AssertUntouchedAsync(await RunAsync(erp: "STANDALONE"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Does_nothing_when_source_unavailable(bool registered)
    {
        Add(Document(1));
        _source.IsAvailable = false;

        await AssertUntouchedAsync(await RunAsync(withSource: registered));
    }

    [Fact]
    public async Task Does_nothing_outside_default_company()
    {
        Add(Document(1));

        await AssertUntouchedAsync(await RunAsync(company: "0002"));
    }

    private async Task AssertUntouchedAsync(SyncResult result)
    {
        Assert.Equal(Nothing, result);
        Assert.Null(await StateAsync());
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Without_the_sap_database_records_the_error_and_does_nothing_else()
    {
        Add(Document(1));

        var result = await RunAsync(sapDatabase: null);

        const string message = "O banco do SAP não está configurado (ConnectionStrings:SapDB).";
        Assert.Equal(Nothing with { Error = message }, result);
        var state = await StateAsync();
        Assert.Equal((message, null, 0L), (state!.LastError, state.StartDate, state.LastDocumentId));
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task No_addon_company_for_the_sap_database_is_an_error()
    {
        Add(Document(1));
        _source.Companies.Clear();

        const string message = "Nenhuma empresa do add-on fiscal corresponde ao banco do SAP desta instalação.";
        Assert.Equal(Nothing with { Error = message }, await RunAsync());

        var state = await StateAsync();
        Assert.Equal((message, 0L), (state!.LastError, state.LastDocumentId));
        Assert.Empty(await RowsAsync());
        Assert.Contains(_logger.Entries, e => e.Message.Contains(SapDatabase)); // o nome do banco só vai para o log
    }

    [Fact]
    public async Task Source_failure_records_LastError_and_does_not_throw()
    {
        Add(Document(1));
        await RunAsync();
        var success = (await StateAsync())!.LastSuccessAt;
        _clock.Advance(TimeSpan.FromMinutes(10));
        const string raw = "Cannot open database \"DBInvOne\" requested by the login. Login failed for user 'sa'.";
        _source.Failure = SqlExceptions.Create(4060, raw);

        var result = await RunAsync();

        // A tela recebe o texto em português; o detalhe técnico só o log tem.
        Assert.Equal("Falha ao ler o banco do add-on fiscal.", result.Error);
        var state = await StateAsync();
        Assert.Equal("Falha ao ler o banco do add-on fiscal.", state!.LastError);
        Assert.Same(_source.Failure, Assert.Single(_sourceLogger.Exceptions));
        Assert.Equal((success, success!.Value.AddMinutes(10)), (state.LastSuccessAt, state.LastRunAt));
        Assert.Equal(1, state.LastDocumentId);

        // A rodada boa seguinte limpa o erro.
        _source.Failure = null;
        await RunAsync();
        Assert.Null((await StateAsync())!.LastError);
    }

    [Fact]
    public async Task Save_failure_records_a_readable_error()
    {
        Add(Document(1));
        var failure = new DbUpdateException("An error occurred while saving the entity changes.",
            SqlExceptions.Create(2601, "Cannot insert duplicate key row in object 'dbo.RECEIVED_DFES'"));

        var result = await RunAsync(interceptor: new ThrowOnSaveInterceptor(e => e.Entity is ReceivedDfe, failure));

        Assert.Equal("Falha ao gravar a cópia das NF-e recebidas.", result.Error);
        Assert.Equal(result.Error, (await StateAsync())!.LastError);
        Assert.Contains(failure, _logger.Exceptions);
        Assert.False(_lock.Held);
    }

    [Fact]
    public async Task Failure_that_cannot_even_be_recorded_still_answers()
    {
        Add(Document(1));

        var result = await RunAsync(interceptor: new ThrowOnSaveInterceptor(_ => true));

        Assert.Equal("Falha ao gravar a cópia das NF-e recebidas.", result.Error);
        Assert.False(_lock.Held);
    }

    /// <summary>Add-on fora do ar não é XML ilegível: a empresa não pode ficar registrada sem filial por isso.</summary>
    [Fact]
    public async Task Addon_failure_while_resolving_the_branch_stops_the_run()
    {
        Add(Document(1));
        _source.OnRead = name => { if (name == nameof(_source.XmlAsync)) throw new TimeoutException("Execution Timeout Expired."); };

        Assert.Equal(Nothing with { Error = "Falha ao ler o banco do add-on fiscal." }, await RunAsync());

        Assert.Equal(0, (await StateAsync())!.LastDocumentId);
        await using var context = Context();
        Assert.Empty(await context.SapAddonCompanies.ToListAsync());
    }

    // ---------- trava ----------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_that_finds_another_in_progress_answers_without_touching_the_state(bool now)
    {
        Add(Document(1));
        await RunAsync();
        var before = await StateAsync();
        _clock.Advance(TimeSpan.FromMinutes(10));
        Add(Document(2));
        _lock.Held = true;

        Assert.Equal(Nothing with { Message = "Já existe uma atualização em andamento." }, await RunAsync(now: now));

        Assert.Equivalent(before, await StateAsync());
        Assert.Single(await RowsAsync());
        Assert.True(_lock.Held); // a trava é da outra execução
    }

    [Fact]
    public async Task Lock_is_held_during_the_run_and_released_after_it()
    {
        Add(Document(1));
        var held = false;
        _source.OnRead = _ => held = _lock.Held;

        await RunAsync();

        Assert.True(held);
        Assert.False(_lock.Held);
    }

    [Fact]
    public async Task Lock_out_of_reach_is_a_readable_error()
    {
        _lock.Failure = SqlExceptions.Create(-2, "Execution Timeout Expired.");

        Assert.Equal(Nothing with { Error = "Falha ao gravar a cópia das NF-e recebidas." }, await RunAsync());
        Assert.Null(await StateAsync());
    }

    // ---------- "Atualizar agora" ----------

    [Fact]
    public async Task On_demand_outside_the_default_company_explains_and_records_nothing()
    {
        Add(Document(1));

        Assert.Equal(Nothing with { Error = "A cópia das NF-e recebidas roda só na empresa padrão desta instalação." },
            await RunAsync(company: "0002", now: true));

        await AssertUntouchedAsync(Nothing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_demand_without_the_addon_connection_explains_and_records_nothing(bool registered)
    {
        _source.IsAvailable = false;

        Assert.Equal(Nothing with { Error = "O banco do add-on fiscal (SapFiscalAddonDB) não está configurado." },
            await RunAsync(withSource: registered, now: true));

        await AssertUntouchedAsync(Nothing);
    }

    [Fact]
    public async Task On_demand_copies_like_the_job()
    {
        Add(Document(1));

        Assert.Equal(new SyncResult(1, 0, 0, null), await RunAsync(now: true));
    }

    // ---------- tradução para SQL Server ----------

    /// <summary>Conta os comandos e responde vazio, sem abrir conexão.</summary>
    private sealed class NoDatabase : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public List<string> Commands { get; } = [];

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }
    }

    [Fact]
    public async Task Existing_documents_are_looked_up_once_for_the_whole_batch()
    {
        var database = new NoDatabase();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").AddInterceptors(database).Options);
        ReceivedDfe Row(int number, string branchCode, int? entry = null) => new()
            { BranchCode = branchCode, AccessKey = Key(number), PurchaseInvoiceDocEntry = entry };

        await PurchaseInvoiceReceivedDfeLink.LinkExistingAsync(context, [Row(1, "01", 5), Row(2, "01", 6)]);
        Assert.Empty(database.Commands); // todas já têm documento

        await PurchaseInvoiceReceivedDfeLink.LinkExistingAsync(context, [Row(1, "01"), Row(2, "02"), Row(3, "01", 5), Row(4, "01")]);

        var sql = Assert.Single(database.Commands);
        Assert.Contains("[ChaveNFe] IN (", sql);
        Assert.Contains("[BranchCode] IN (", sql);
        Assert.Contains($"[InvoiceStatus] <> {(int)InvoiceStatus.Cancelled}", sql);
    }

    [Fact]
    public void Queries_translate_to_sql_server()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

        var recheck = SapReceivedDocumentSyncService.RecheckQuery(context, 10).ToQueryString();
        Assert.Contains("[AddonDocumentId] > @", recheck);
        // Só as chaves: o índice cobre a consulta. Com o cabeçalho junto, o SQL Server prefere varrer a tabela.
        Assert.DoesNotContain("[IssuerName]", recheck);
        // Os XMLs guardados na linha não são lidos por nenhuma rodada.
        foreach (var sql in new[]
                 {
                     recheck, SapReceivedDocumentSyncService.RowsByKey(context, ["01"], [Key(1)]).ToQueryString(),
                     SapReceivedDocumentSyncService.RowsByAddonId(context, [1, 2]).ToQueryString(),
                     SapReceivedDocumentSyncService.RowsById(context, [1, 2]).ToQueryString(),
                     ReceivedDfeCoverageSituationCalculator.Rows(context, [1, 2]).ToQueryString(),
                 })
        {
            Assert.DoesNotContain("[Xml]", sql);
            Assert.DoesNotContain("[ManifestationProcEventXml]", sql);
        }

        Assert.Contains("[SapDocEntry] IS NULL", recheck);
        Assert.Contains("ORDER BY", recheck);
        Assert.Contains("RECEIVED_DFES", SapReceivedDocumentSyncService.RowsByKey(context, ["01"], [Key(1)]).ToQueryString());
        Assert.Contains("[AddonDocumentId] ", SapReceivedDocumentSyncService.RowsByAddonId(context, [1, 2]).ToQueryString());
        Assert.Contains("[RowId]", SapReceivedDocumentSyncService.EnteredInvoices(context, [1, 2]).ToQueryString());
        Assert.Contains("[PurchaseInvoiceDocEntry] IS NOT NULL", SapReceivedDocumentSyncService.EnteredRowIds(context).ToQueryString());

        Assert.Contains("[PurchaseInvoiceDocEntry]", ReceivedDfeCoverageSituationCalculator.Rows(context, [1, 2]).ToQueryString());
        Assert.Contains("PURCHASE_INVOICES", ReceivedDfeCoverageSituationCalculator.Lines(context, [1, 2]).ToQueryString());
        foreach (var sql in new[]
                 {
                     ReceivedDfeCoverageSituationCalculator.OwnLinks(context, [1, 2]).ToQueryString(),
                     ReceivedDfeCoverageSituationCalculator.CounterNoteLinks(context, [1, 2]).ToQueryString(),
                 })
        {
            Assert.Contains("FISCAL_COVERAGE_LINKS", sql);
            Assert.Contains("[Side]", sql);
            Assert.Contains("[Status]", sql);
        }

        Assert.Contains("[ProducerInvoiceItemKey]",
            ReceivedDfeCoverageSituationCalculator.CounterNoteLinks(context, [1, 2]).ToQueryString());
    }
}
