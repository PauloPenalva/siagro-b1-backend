using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Application.Tests.Sap;

public class InvOneFiscalDocumentSourceTests
{
    private const string Key = "35261112345678000199550010000012341000012345";

    private static InvOneDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<InvOneDbContext>()
            .UseInMemoryDatabase($"invone-{Guid.NewGuid()}").Options);

    private static SapInvoiceRef[] Refs(IEnumerable<int> docEntries, int? branch = 1) =>
        docEntries.Select(d => new SapInvoiceRef(d, branch)).ToArray();

    private static InvOneProcess P(int docEntry, int status = 4, string? key = Key, int docType = 13,
        bool? canceled = null, string? protocol = "135", int company = 1) =>
        new() { CompanyId = company, DocType = docType, DocEntry = docEntry, KeyNfe = key, StatusId = status,
            IsCanceled = canceled, ProtocolNumber = protocol };

    [Fact]
    public async Task Returns_key_authorized_and_protocol_only_for_ar_invoices()
    {
        using var db = CreateDb();
        db.Processes.AddRange(P(1), P(2, docType: 18), P(3));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2]));

        Assert.Single(result);
        Assert.Equal(Key, result[1].AccessKey);
        Assert.True(result[1].Authorized);
        Assert.False(result[1].Cancelled);
        Assert.Equal("135", result[1].Protocol);
        Assert.False(result.ContainsKey(3)); // fora da lista
    }

    [Fact]
    public async Task Transient_and_authorized_rows_are_not_rejections_and_carry_no_reason()
    {
        // R23 (catálogo ProcessStatus conferido em 27/11/2026): só 5, 12 e 25 são rejeição; 7 (transitório) e 4 não.
        using var db = CreateDb();
        db.Processes.AddRange(P(1), P(3, status: 7));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 3]));

        Assert.All(result.Values, info =>
        {
            Assert.False(info.Rejected);
            Assert.Null(info.StatusReason);
        });
    }

    [Fact]
    public async Task Marks_cancelled_by_status_or_flag()
    {
        using var db = CreateDb();
        db.Processes.AddRange(P(1, status: 10), P(2, status: 5, canceled: true), P(3, status: 5, canceled: false));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2, 3]));

        Assert.True(result[1].Cancelled);
        Assert.True(result[2].Cancelled);
        Assert.False(result[3].Cancelled);
        Assert.False(result[3].Authorized);
    }

    [Theory]
    [InlineData("3526 1112-3456.78000199550010000012341000012345", Key)]
    [InlineData("12345", null)]
    [InlineData(null, null)]
    public async Task Normalizes_access_key_to_44_digits_or_null(string? raw, string? expected)
    {
        using var db = CreateDb();
        db.Processes.Add(P(1, key: raw));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1]));

        Assert.Equal(expected, result[1].AccessKey);
    }

    [Fact]
    public async Task Resend_rows_prefer_authorized_then_cancelled()
    {
        using var db = CreateDb();
        db.Processes.AddRange(
            P(1, status: 5, protocol: "a"), P(1, status: 4, protocol: "b"),
            P(2, status: 5, protocol: "c"), P(2, status: 10, protocol: "d"));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2]));

        Assert.Equal("b", result[1].Protocol);
        Assert.True(result[1].Authorized);
        Assert.Equal("d", result[2].Protocol);
        Assert.True(result[2].Cancelled);
    }

    [Fact]
    public async Task Handles_more_than_one_thousand_doc_entries()
    {
        using var db = CreateDb();
        for (var i = 1; i <= 2500; i++) db.Processes.Add(P(i));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db)
            .GetForInvoicesAsync(Refs(Enumerable.Range(1, 2500)));

        Assert.Equal(2500, result.Count);
    }

    [Fact]
    public async Task Null_source_is_unavailable_and_empty()
    {
        var source = new NullSapFiscalDocumentSource();

        Assert.False(source.IsAvailable);
        Assert.Empty(await source.GetForInvoicesAsync(Refs([1, 2])));
    }

    [Fact]
    public async Task Same_doc_entry_under_another_company_is_ignored()
    {
        using var db = CreateDb();
        db.Processes.AddRange(P(1, company: 3, protocol: "outra-base"), P(2, company: 1, protocol: "certa"));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2], branch: 1));

        Assert.False(result.ContainsKey(1));
        Assert.Equal("certa", result[2].Protocol);
    }

    [Fact]
    public async Task Picks_the_row_of_the_requested_branch_when_companies_collide()
    {
        using var db = CreateDb();
        db.Processes.AddRange(P(1, company: 3, protocol: "base3"), P(1, company: 4, protocol: "base4"));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db)
            .GetForInvoicesAsync([new SapInvoiceRef(1, 4)]);

        Assert.Equal("base4", result[1].Protocol);
    }

    [Fact]
    public async Task Null_branch_matches_nothing()
    {
        using var db = CreateDb();
        db.Processes.Add(P(1));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db)
            .GetForInvoicesAsync([new SapInvoiceRef(1, null)]);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Duplicate_rows_of_same_status_are_picked_deterministically()
    {
        // A ordem de inserção é invertida entre os dois bancos: o resultado tem de ser o mesmo.
        string?[] Run(bool reversed)
        {
            using var db = CreateDb();
            var rows = new[]
            {
                P(1, status: 4, protocol: "100", key: Key), P(1, status: 4, protocol: "200", key: Key, canceled: false),
                P(2, status: 10, protocol: "300"), P(2, status: 10, protocol: "400", canceled: true),
                P(3, status: 5, protocol: "500"), P(3, status: 6, protocol: "600"),
            };
            if (reversed) Array.Reverse(rows);
            db.Processes.AddRange(rows);
            db.SaveChanges();
            var r = new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2, 3])).GetAwaiter().GetResult();
            return [r[1].Protocol, r[2].Protocol, r[3].Protocol];
        }

        var forward = Run(false);
        var backward = Run(true);

        Assert.Equal(forward, backward);
    }

    [Fact]
    public async Task Null_protocol_and_null_key_rows_are_tolerated()
    {
        using var db = CreateDb();
        db.Processes.AddRange(
            P(1, status: 2, key: null, protocol: null),
            P(1, status: 3, key: null, protocol: null),
            P(2, status: 4, key: null, protocol: null));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2]));

        Assert.Null(result[1].AccessKey);
        Assert.Null(result[1].Protocol);
        Assert.True(result[2].Authorized);
        Assert.Null(result[2].AccessKey);
    }

    [Fact]
    public async Task Row_with_null_company_or_doc_entry_is_ignored()
    {
        using var db = CreateDb();
        db.Add(new InvOneProcess { CompanyId = null, DocType = 13, DocEntry = 1, StatusId = 4 });
        db.Add(new InvOneProcess { CompanyId = 1, DocType = null, DocEntry = 1, StatusId = 4 });
        db.Add(new InvOneProcess { CompanyId = 1, DocType = 13, DocEntry = null, StatusId = 4 });
        db.Add(new InvOneProcess { CompanyId = 1, DocType = 13, DocEntry = 1, StatusId = null });
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1]));

        // Só a linha com StatusId nulo tem identidade completa; sem status ela não é autorizada.
        Assert.False(result[1].Authorized);
        Assert.Single(result);
    }

    [Fact]
    public async Task Credit_memos_are_read_by_their_own_doc_type()
    {
        // DocEntry 1 existe como invoice (13) e como Credit Memo (14): são documentos diferentes.
        using var db = CreateDb();
        db.Processes.AddRange(P(1, status: 10, key: null), P(1, docType: InvOneFiscalDocumentSource.ArCreditMemoDocType));
        await db.SaveChangesAsync();
        var source = new InvOneFiscalDocumentSource(db);

        var creditMemos = await source.GetForCreditMemosAsync(Refs([1]));
        var invoices = await source.GetForInvoicesAsync(Refs([1]));

        Assert.True(creditMemos[1].Authorized);
        Assert.False(creditMemos[1].Cancelled);
        Assert.Equal(Key, creditMemos[1].AccessKey);
        Assert.True(invoices[1].Cancelled);
        Assert.Null(invoices[1].AccessKey);
    }

    [Fact]
    public async Task Invoice_rows_never_answer_for_a_credit_memo()
    {
        using var db = CreateDb();
        db.Processes.Add(P(1));
        await db.SaveChangesAsync();

        Assert.Empty(await new InvOneFiscalDocumentSource(db).GetForCreditMemosAsync(Refs([1])));
    }

    [Fact]
    public async Task Null_source_knows_no_credit_memo()
    {
        ISapFiscalDocumentSource source = new NullSapFiscalDocumentSource();

        Assert.Empty(await source.GetForCreditMemosAsync(Refs([1])));
    }

    [Fact]
    public void Credit_memo_query_translates_with_its_doc_type()
    {
        using var db = new InvOneDbContext(new DbContextOptionsBuilder<InvOneDbContext>()
            .UseSqlServer("Server=localhost;Database=DBInvOne;User Id=x;Password=x;TrustServerCertificate=True;")
            .Options);

        var sql = InvOneFiscalDocumentSource.BuildCreditMemoQuery(db, [1, 2], [1]).ToQueryString();

        Assert.Contains("[DocType] = 14", sql);
    }

    [Fact]
    public void Real_sqlserver_model_is_keyless_and_query_translates()
    {
        using var db = new InvOneDbContext(new DbContextOptionsBuilder<InvOneDbContext>()
            .UseSqlServer("Server=localhost;Database=DBInvOne;User Id=x;Password=x;TrustServerCertificate=True;")
            .Options);

        var entity = db.Model.FindEntityType(typeof(InvOneProcess))!;
        Assert.Null(entity.FindPrimaryKey());

        var sql = InvOneFiscalDocumentSource.BuildQuery(db, [1, 2], [1]).ToQueryString();
        Assert.Contains("[Process]", sql);
        Assert.Contains("[DocType] = 13", sql);
    }

    private static InvOneDbContext CreateSqlServerDb() =>
        new(new DbContextOptionsBuilder<InvOneDbContext>()
            .UseSqlServer("Server=localhost;Database=DBInvOne;User Id=x;Password=x;TrustServerCertificate=True;")
            .Options);

    [Fact]
    public void Invoice_status_query_does_not_read_the_signed_xml()
    {
        using var db = CreateSqlServerDb();

        // A sincronização de minuto em minuto passa por aqui: o XML (~4 KB por NF) não pode vir junto.
        var sql = InvOneFiscalDocumentSource.BuildStatusQuery(InvOneFiscalDocumentSource.BuildQuery(db, [1, 2], [1]))
            .ToQueryString();

        Assert.Contains("[DocType] = 13", sql);
        Assert.Contains("[KeyNfe]", sql);
        Assert.DoesNotContain("XmlEnvAssinado", sql);
    }

    [Fact]
    public void Credit_memo_status_query_does_not_read_the_signed_xml()
    {
        using var db = CreateSqlServerDb();

        var sql = InvOneFiscalDocumentSource
            .BuildStatusQuery(InvOneFiscalDocumentSource.BuildCreditMemoQuery(db, [1, 2], [1]))
            .ToQueryString();

        Assert.Contains("[DocType] = 14", sql);
        Assert.DoesNotContain("XmlEnvAssinado", sql);
    }

    [Fact]
    public void Purpose_query_reads_the_signed_xml()
    {
        using var db = CreateSqlServerDb();

        var sql = InvOneFiscalDocumentSource.BuildPurposeQuery(db, [1, 2], [1]).ToQueryString();

        Assert.Contains("[DocType] = 13", sql);
        Assert.Contains("[XmlEnvAssinado]", sql);
    }

    // ---- finalidade da NF-e (finNFe) lida do XML assinado ----

    private const string PurposeXml = "<NFe><infNFe><ide><tpNF>1</tpNF><finNFe>1</finNFe></ide></infNFe></NFe>";

    private static byte[] Deflate(string xml, Encoding encoding)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = encoding.GetBytes(xml);
            deflate.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    [Fact]
    public void Reads_the_purpose_from_raw_deflate_utf8() =>
        Assert.Equal("1", InvOneFiscalDocumentSource.ReadPurpose(Deflate(PurposeXml, Encoding.UTF8)));

    [Fact]
    public void Reads_the_purpose_from_utf16() =>
        Assert.Equal("1", InvOneFiscalDocumentSource.ReadPurpose(Deflate(PurposeXml, Encoding.Unicode)));

    [Fact]
    public void Reads_the_purpose_from_utf16_with_bom() =>
        Assert.Equal("1", InvOneFiscalDocumentSource.ReadPurpose(DeflateWithBom(PurposeXml, Encoding.Unicode)));

    [Fact]
    public void Reads_the_purpose_from_utf8_with_bom() =>
        Assert.Equal("1", InvOneFiscalDocumentSource.ReadPurpose(DeflateWithBom(PurposeXml, new UTF8Encoding(true))));

    private static byte[] DeflateWithBom(string xml, Encoding encoding)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
            deflate.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    [Fact]
    public void Complement_invoice_reads_two() =>
        Assert.Equal("2", InvOneFiscalDocumentSource.ReadPurpose(
            Deflate(PurposeXml.Replace("<finNFe>1", "<finNFe>2"), Encoding.UTF8)));

    [Theory]
    [InlineData(null)]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4 })]
    public void Unreadable_xml_has_no_purpose(byte[]? raw) =>
        Assert.Null(InvOneFiscalDocumentSource.ReadPurpose(raw));

    [Fact]
    public void Xml_without_the_tag_has_no_purpose() =>
        Assert.Null(InvOneFiscalDocumentSource.ReadPurpose(Deflate("<NFe/>", Encoding.UTF8)));

    [Fact]
    public async Task Purposes_ignore_credit_memos_and_unauthorized_rows()
    {
        using var db = CreateDb();
        var authorized = P(1);
        authorized.XmlEnvAssinado = Deflate(PurposeXml, Encoding.UTF8);
        var unauthorized = P(2, status: 2);
        unauthorized.XmlEnvAssinado = Deflate(PurposeXml, Encoding.UTF8);
        var creditMemo = P(3, docType: 14);
        creditMemo.XmlEnvAssinado = Deflate(PurposeXml.Replace("<finNFe>1", "<finNFe>4"), Encoding.UTF8);
        db.Processes.AddRange(authorized, unauthorized, creditMemo);
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetInvoicePurposesAsync(Refs([1, 2, 3]));

        var only = Assert.Single(result);
        Assert.Equal(1, only.Key);
        Assert.Equal("1", only.Value);
    }

    // ---- R23 (conferido no banco real em 27/11/2026): empresa pelo SettingCompany, rejeição, motivo e data ----

    private const string ProductionDb = "SBO_YOKOTOBI_PRD";
    private const string TestCompanyDb = "SBO_YOKOTOBI_YJ_TST";

    private static SapServiceLayerOptions Options(string? sapDatabase) =>
        new("https://sap:50000/b1s/v1/", sapDatabase, "manager", "secret", false, sapDatabase);

    /// <summary>As empresas do InvOne da Yokotobi como estão no DBInvOne compartilhado.</summary>
    private static void SeedYokotobiCompanies(InvOneDbContext db)
    {
        var id = 0;
        foreach (var company in new[] { 1, 3, 4, 5, 6, 8, 9 })
            db.SettingCompanies.Add(new InvOneSettingCompany { Id = ++id, CompanyId = company, CompanyDb = ProductionDb });
        foreach (var company in new[] { 7, 91, 93, 94, 95, 96, 99 })
            db.SettingCompanies.Add(new InvOneSettingCompany { Id = ++id, CompanyId = company, CompanyDb = TestCompanyDb });
    }

    private static InvOneProcess Row(int docEntry, int company, int status, long batch, string? key = Key,
        DateTime? authorizedAt = null)
    {
        var row = P(docEntry, status: status, key: key, company: company);
        row.BatchId = batch;
        row.DataDeAutorizacao = authorizedAt;
        return row;
    }

    [Fact]
    public async Task Production_branch_seven_is_found_under_its_invone_company_eight()
    {
        // Na produção a filial 7 (Arapoti) é a empresa 8 do InvOne: a regra antiga (CompanyId = BPLId) nunca achava.
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        db.Processes.Add(Row(500, company: 8, status: 4, batch: 1));
        await db.SaveChangesAsync();

        var source = new InvOneFiscalDocumentSource(db, sapOptions: Options(ProductionDb));
        var single = await source.GetForInvoicesAsync([new SapInvoiceRef(500, 7)]);
        var all = await source.GetAllForInvoicesAsync([new SapInvoiceRef(500, 7)]);

        Assert.True(single[500].Authorized);
        Assert.True(Assert.Single(all[500]).Authorized);
    }

    [Fact]
    public async Task Test_company_reads_its_own_row_and_never_the_production_row_with_the_same_doc_entry()
    {
        // Base de teste: filial 3 (Pilar) = empresa 93. A produção tem a empresa 3 com o mesmo DocEntry 310026.
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        db.Processes.AddRange(
            Row(310026, company: 3, status: 17, batch: 10, key: Key.Replace("1234", "9999")),
            Row(310026, company: 93, status: 12, batch: 20));
        db.ProcessHists.Add(new InvOneProcessHist { Id = 1, BatchId = 20, StatusId = 12, Hist = "[O Certificado está vencido!]" });
        await db.SaveChangesAsync();

        // Nome do banco em outra caixa: a comparação não diferencia maiúsculas.
        var source = new InvOneFiscalDocumentSource(db, sapOptions: Options("sbo_yokotobi_yj_tst"));
        var single = await source.GetForInvoicesAsync([new SapInvoiceRef(310026, 3)]);
        var all = await source.GetAllForInvoicesAsync([new SapInvoiceRef(310026, 3)]);

        Assert.Equal(Key, single[310026].AccessKey);
        Assert.True(single[310026].Rejected);
        Assert.Equal("[O Certificado está vencido!]", single[310026].StatusReason);
        var mine = Assert.Single(all[310026]);
        Assert.Equal(Key, mine.AccessKey);
    }

    [Fact]
    public async Task Known_database_missing_from_a_filled_setting_company_matches_nothing()
    {
        // Falha fechada: pela regra da filial, a filial 7 da produção leria a empresa 7 do InvOne — que é da base de TESTE.
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        db.Processes.AddRange(Row(1, company: 7, status: 4, batch: 1), Row(2, company: 1, status: 4, batch: 2));
        await db.SaveChangesAsync();

        var source = new InvOneFiscalDocumentSource(db, sapOptions: Options("SBO_OUTRA_EMPRESA"));

        Assert.Empty(await source.GetForInvoicesAsync([new SapInvoiceRef(1, 7), new SapInvoiceRef(2, 1)]));
        Assert.Empty(await source.GetAllForInvoicesAsync([new SapInvoiceRef(1, 7)]));
        Assert.Empty(await source.GetForCreditMemosAsync([new SapInvoiceRef(1, 7)]));
        Assert.Empty(await source.GetInvoicePurposesAsync([new SapInvoiceRef(1, 7)]));
    }

    [Fact]
    public async Task Empty_setting_company_falls_back_to_branch_matching()
    {
        using var db = CreateDb();
        db.Processes.AddRange(Row(1, company: 1, status: 4, batch: 1), Row(1, company: 8, status: 10, batch: 2));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db, sapOptions: Options(ProductionDb))
            .GetForInvoicesAsync(Refs([1], branch: 1));

        Assert.True(result[1].Authorized);
        Assert.False(result[1].Cancelled);
        Assert.False(result[1].CompanyScoped);
    }

    [Fact]
    public async Task Rows_chosen_by_the_company_rule_are_company_scoped()
    {
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        db.Processes.Add(Row(1, company: 8, status: 5, batch: 1, key: null));
        await db.SaveChangesAsync();

        var source = new InvOneFiscalDocumentSource(db, sapOptions: Options(ProductionDb));

        Assert.True((await source.GetForInvoicesAsync([new SapInvoiceRef(1, 7)]))[1].CompanyScoped);
        Assert.True(Assert.Single((await source.GetAllForInvoicesAsync([new SapInvoiceRef(1, 7)]))[1]).CompanyScoped);
    }

    [Fact]
    public async Task Cancellation_authorized_status_is_cancelled()
    {
        using var db = CreateDb();
        db.Processes.Add(Row(1, company: 1, status: 28, batch: 1));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1]));

        Assert.True(result[1].Cancelled);
        Assert.False(result[1].Authorized);
    }

    [Fact]
    public async Task First_callers_cancellation_does_not_poison_the_company_cache()
    {
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        db.Processes.Add(Row(500, company: 8, status: 4, batch: 1));
        await db.SaveChangesAsync();
        var source = new InvOneFiscalDocumentSource(db, sapOptions: Options(ProductionDb));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.GetForInvoicesAsync([new SapInvoiceRef(500, 7)], new CancellationToken(canceled: true)));

        Assert.True((await source.GetForInvoicesAsync([new SapInvoiceRef(500, 7)]))[500].Authorized);
    }

    [Fact]
    public async Task Unknown_sap_database_falls_back_to_branch_matching()
    {
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        db.Processes.AddRange(Row(1, company: 8, status: 4, batch: 1));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db, sapOptions: Options(null))
            .GetForInvoicesAsync([new SapInvoiceRef(1, 7)]);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Company_matching_applies_to_credit_memos_and_purposes()
    {
        using var db = CreateDb();
        SeedYokotobiCompanies(db);
        var memo = Row(40, company: 9, status: 4, batch: 1);
        memo.DocType = 14;
        var invoice = Row(41, company: 9, status: 4, batch: 2);
        invoice.XmlEnvAssinado = Deflate(PurposeXml, Encoding.UTF8);
        var otherCompanyInvoice = Row(41, company: 93, status: 4, batch: 3);
        otherCompanyInvoice.XmlEnvAssinado = Deflate(PurposeXml.Replace("<finNFe>1", "<finNFe>2"), Encoding.UTF8);
        db.Processes.AddRange(memo, invoice, otherCompanyInvoice);
        await db.SaveChangesAsync();

        var source = new InvOneFiscalDocumentSource(db, sapOptions: Options(ProductionDb));

        Assert.True((await source.GetForCreditMemosAsync([new SapInvoiceRef(40, 8)]))[40].Authorized);
        Assert.Equal("1", (await source.GetInvoicePurposesAsync([new SapInvoiceRef(41, 8)]))[41]);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(12)]
    [InlineData(25)]
    public async Task Rejected_denied_and_internal_error_carry_the_newest_history_text(int status)
    {
        using var db = CreateDb();
        db.Processes.Add(Row(1, company: 1, status: status, batch: 77));
        db.ProcessHists.AddRange(
            new InvOneProcessHist { Id = 5, BatchId = 77, StatusId = 1, Hist = "Em processamento" },
            new InvOneProcessHist { Id = 9, BatchId = 77, StatusId = status, Hist = "  Rejeição 539: duplicidade  " },
            new InvOneProcessHist { Id = 12, BatchId = 78, StatusId = 5, Hist = "outro lote" });
        await db.SaveChangesAsync();

        var source = new InvOneFiscalDocumentSource(db);
        var single = (await source.GetForInvoicesAsync(Refs([1])))[1];
        var all = Assert.Single((await source.GetAllForInvoicesAsync(Refs([1])))[1]);

        Assert.True(single.Rejected);
        Assert.Equal("Rejeição 539: duplicidade", single.StatusReason);
        Assert.True(all.Rejected);
        Assert.Equal("Rejeição 539: duplicidade", all.StatusReason);
    }

    [Fact]
    public async Task Long_history_text_is_cut_to_the_reason_column_and_missing_history_gives_no_reason()
    {
        using var db = CreateDb();
        db.Processes.AddRange(Row(1, company: 1, status: 5, batch: 1), Row(2, company: 1, status: 5, batch: 2));
        db.ProcessHists.Add(new InvOneProcessHist { Id = 1, BatchId = 1, StatusId = 5, Hist = new string('x', 800) });
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1, 2]));

        Assert.Equal(500, result[1].StatusReason!.Length);
        Assert.True(result[2].Rejected);
        Assert.Null(result[2].StatusReason);
    }

    [Fact]
    public async Task Authorized_row_carries_the_authorization_date()
    {
        var at = new DateTime(2026, 11, 28, 14, 12, 33);
        using var db = CreateDb();
        db.Processes.AddRange(Row(1, company: 1, status: 4, batch: 1, authorizedAt: at),
            Row(2, company: 1, status: 5, batch: 2, authorizedAt: at));
        await db.SaveChangesAsync();

        var source = new InvOneFiscalDocumentSource(db);
        var single = await source.GetForInvoicesAsync(Refs([1, 2]));
        var all = await source.GetAllForInvoicesAsync(Refs([1]));

        Assert.Equal(at, single[1].AuthorizedAt);
        Assert.Null(single[2].AuthorizedAt);
        Assert.Equal(at, Assert.Single(all[1]).AuthorizedAt);
        Assert.False(single[1].Rejected);
        Assert.Null(single[1].StatusReason);
    }

    [Fact]
    public async Task Authorized_row_still_wins_over_an_earlier_rejection()
    {
        using var db = CreateDb();
        db.Processes.AddRange(Row(1, company: 1, status: 5, batch: 1), Row(1, company: 1, status: 4, batch: 2));
        await db.SaveChangesAsync();

        var result = await new InvOneFiscalDocumentSource(db).GetForInvoicesAsync(Refs([1]));

        Assert.True(result[1].Authorized);
        Assert.False(result[1].Rejected);
    }

    [Fact]
    public void Real_sqlserver_model_maps_the_new_columns_and_history_query_translates()
    {
        using var db = CreateSqlServerDb();

        Assert.Null(db.Model.FindEntityType(typeof(InvOneProcessHist))!.FindPrimaryKey());
        Assert.Null(db.Model.FindEntityType(typeof(InvOneSettingCompany))!.FindPrimaryKey());

        var status = InvOneFiscalDocumentSource.BuildStatusQuery(InvOneFiscalDocumentSource.BuildQuery(db, [1], [8]))
            .ToQueryString();
        Assert.Contains("[BatchId]", status);
        Assert.Contains("[DataDeAutorizacao]", status);

        var history = InvOneFiscalDocumentSource.BuildHistoryQuery(db, [1L, 2L]).ToQueryString();
        Assert.Contains("[ProcessHist]", history);
        Assert.Contains("[Hist]", history);
        Assert.DoesNotContain("[DateAdd]", history);

        var companies = db.SettingCompanies.Select(c => new { c.CompanyId, c.CompanyDb }).ToQueryString();
        Assert.Contains("[SettingCompany]", companies);
        Assert.DoesNotContain("CompanyName", companies);
    }

    [Fact]
    public async Task Purchase_invoices_are_unknown_to_the_invone_and_null_sources()
    {
        using var db = CreateDb();
        ISapFiscalDocumentSource invOne = new InvOneFiscalDocumentSource(db);
        ISapFiscalDocumentSource none = new NullSapFiscalDocumentSource();

        Assert.False(invOne.KnowsPurchaseInvoices);
        Assert.False(none.KnowsPurchaseInvoices);
        Assert.Empty(await invOne.GetForPurchaseInvoicesAsync([new SapInvoiceRef(1, 7)]));
        Assert.Empty(await none.GetForPurchaseInvoicesAsync([new SapInvoiceRef(1, 7)]));
    }

    [Fact]
    public async Task Purchase_credit_notes_are_unknown_to_the_invone_and_null_sources()
    {
        using var db = CreateDb();
        ISapFiscalDocumentSource invOne = new InvOneFiscalDocumentSource(db);
        ISapFiscalDocumentSource none = new NullSapFiscalDocumentSource();

        Assert.False(invOne.KnowsPurchaseCreditNotes);
        Assert.False(none.KnowsPurchaseCreditNotes);
        Assert.Empty(await invOne.GetForPurchaseCreditNotesAsync([new SapInvoiceRef(1, 7)]));
        Assert.Empty(await none.GetForPurchaseCreditNotesAsync([new SapInvoiceRef(1, 7)]));
    }
}
