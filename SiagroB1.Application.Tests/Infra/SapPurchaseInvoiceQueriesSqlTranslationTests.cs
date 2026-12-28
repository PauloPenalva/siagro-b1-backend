using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Infra;

/// <summary>
/// As consultas da nota de entrada do SAP (GAC-1226 fatia 3) traduzem para SQL Server. O InMemory avalia LINQ que o SQL
/// Server recusaria; aqui o provedor real monta o SQL (<c>ToQueryString</c>) sem abrir conexão.
/// </summary>
public class SapPurchaseInvoiceQueriesSqlTranslationTests
{
    private static SapErpDbContext SqlServer() => new(new DbContextOptionsBuilder<SapErpDbContext>()
        .UseSqlServer("Server=localhost;Database=SBO_TEST;User Id=x;Password=x;TrustServerCertificate=True;").Options);

    [Fact]
    public void Supplier_note_lookup_filters_supplier_number_model_and_live_rows_in_sql()
    {
        using var sap = SqlServer();

        var sql = SapPurchaseInvoiceReader.SupplierNoteQuery(sap, "F022920", 992115).ToQueryString();

        Assert.Contains("[OPCH]", sql);
        Assert.Contains("[CardCode] = @", sql);
        Assert.Contains("[Serial] = @", sql);
        Assert.Contains("[Model] = N'39'", sql);
        Assert.Contains("[CANCELED]", sql);
        Assert.Contains("[draftKey]", sql);
        Assert.Contains("[UpdateDate]", sql);
        Assert.Contains("[DocTotal]", sql);
    }

    [Fact]
    public void Doc_entry_lookups_translate()
    {
        using var sap = SqlServer();

        var one = SapPurchaseInvoiceReader.ByDocEntryQuery(sap, 5001).ToQueryString();
        var many = SapPurchaseInvoiceReader.ByDocEntriesQuery(sap, [5001, 5002, 5003]).ToQueryString();

        Assert.Contains("[OPCH]", one);
        Assert.Contains("[DocEntry] = @", one);
        Assert.Contains("[OPCH]", many);
        Assert.Contains("[DocEntry]", many);
    }

    /// <summary>H2: a adoção confere o fornecedor e a chave de acesso da nota (colunas conferidas no banco real).</summary>
    [Fact]
    public void Doc_entry_lookup_reads_supplier_and_access_key()
    {
        using var sap = SqlServer();

        var sql = SapPurchaseInvoiceReader.ByDocEntryQuery(sap, 5001).ToQueryString();

        Assert.Contains("[CardCode]", sql);
        Assert.Contains("[U_ChaveAcesso]", sql);
    }

    /// <summary>Revisão final (Important 1): nota viva do fornecedor com a chave da NF-e do produtor em U_ChaveAcesso.</summary>
    [Fact]
    public void Live_note_by_access_key_translates()
    {
        using var sap = SqlServer();

        var sql = SapPurchaseInvoiceReader.LiveByAccessKeyQuery(sap, "F008055",
            "35261112345678000199550010000003361000003361", 139138).ToQueryString();

        Assert.Contains("[OPCH]", sql);
        Assert.Contains("[CardCode] = @", sql);
        Assert.Contains("[U_ChaveAcesso] = @", sql);
        Assert.Contains("[CANCELED] = 'N'", sql);
        Assert.Contains("[DocEntry] <> @", sql);
        Assert.Contains("ORDER BY", sql);
    }

    [Fact]
    public void Lines_and_line_taxes_translate()
    {
        using var sap = SqlServer();

        var lines = SapPurchaseInvoiceReader.LinesQuery(sap, 5001).ToQueryString();
        var taxes = SapPurchaseInvoiceReader.LineTaxesQuery(sap, 5001).ToQueryString();

        Assert.Contains("[PCH1]", lines);
        Assert.Contains("[CFOPCode]", lines);
        Assert.Contains("[CSTCode]", lines);
        Assert.Contains("[CSTfPIS]", lines);
        Assert.Contains("[CSTfCOFINS]", lines);
        Assert.Contains("[TaxCode]", lines);
        // BE-I3b: quantidade e total da linha para casar o imposto pelo conteúdo.
        Assert.Contains("[Quantity]", lines);
        Assert.Contains("[LineTotal]", lines);
        Assert.Contains("[PCH4]", taxes);
        Assert.Contains("[OSTT]", taxes);
        Assert.Contains("[staType]", taxes);
        Assert.Contains("[AbsId]", taxes);
        Assert.Contains("[BaseSum]", taxes);
        Assert.Contains("[TaxSum]", taxes);
        Assert.Contains("[TaxRate]", taxes);
    }

    [Fact]
    public void Line_amounts_translate()
    {
        using var sap = SqlServer();

        var sql = SapPurchaseInvoiceReader.LineAmountsQuery(sap, 5001).ToQueryString();

        Assert.Contains("[PCH1]", sql);
        Assert.Contains("[DocEntry] = @", sql);
        Assert.Contains("[ItemCode]", sql);
        Assert.Contains("[Quantity]", sql);
        Assert.Contains("[LineTotal]", sql);
    }

    /// <summary>GAC-1226 A2: cabeçalho da nota que o fiscal já lançou, para a adoção.</summary>
    [Fact]
    public void Adoptable_note_translates()
    {
        using var sap = SqlServer();

        var sql = SapPurchaseInvoiceReader.AdoptableNoteQuery(sap, 5001).ToQueryString();

        Assert.Contains("[OPCH]", sql);
        Assert.Contains("[DocEntry] = @", sql);
        Assert.Contains("[BPLId]", sql);
        Assert.Contains("[U_ChaveAcesso]", sql);
        Assert.Contains("[WTSum]", sql);
        Assert.Contains("[CANCELED]", sql);
    }

    /// <summary>GAC-1226 parte B: a marca da NF mãe, o CFOP da linha e as notas referenciadas (PCH21).</summary>
    [Fact]
    public void Future_delivery_reads_translate()
    {
        using var sap = SqlServer();

        Assert.Contains("[isIns] = 'Y'", SapPurchaseInvoiceReader.AdoptableNoteQuery(sap, 5001).ToQueryString());
        Assert.Contains("[CFOPCode]", SapPurchaseInvoiceReader.AdoptableLinesQuery(sap, 5001).ToQueryString());

        var references = SapPurchaseInvoiceReader.NoteReferencesQuery(sap, 5001).ToQueryString();
        Assert.Contains("[PCH21]", references);
        Assert.Contains("[DocEntry] = @", references);
        Assert.Contains("[RefObjType] = N'18'", references);
        Assert.Contains("[RefDocEntr]", references);
        Assert.Contains("[RefAccKey]", references);
        Assert.Contains("[AccessKey]", references);
        Assert.Matches(@"ORDER BY \[\w+\]\.\[LineNum\], \[\w+\]\.\[RefType\]", references);
    }

    /// <summary>As tabelas do SAP não podem entrar nas migrations do Siagro.</summary>
    [Fact]
    public void Sap_reference_table_is_only_in_the_sap_model()
    {
        using var sap = SqlServer();
        using var app = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);
        using var common = new CommonDbContext(new DbContextOptionsBuilder<CommonDbContext>()
            .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);
        var type = typeof(SiagroB1.Domain.Entities.SAP.SapPurchaseInvoiceReference);

        Assert.Equal(["DocEntry", "LineNum", "RefType"], sap.Model.FindEntityType(type)!.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Null(app.Model.FindEntityType(type));
        Assert.Null(common.Model.FindEntityType(type));
    }

    [Fact]
    public void Adoptable_lines_translate_ordered_by_line_number()
    {
        using var sap = SqlServer();

        var sql = SapPurchaseInvoiceReader.AdoptableLinesQuery(sap, 5001).ToQueryString();

        Assert.Contains("[PCH1]", sql);
        Assert.Contains("[DocEntry] = @", sql);
        Assert.Contains("[Dscription]", sql);
        Assert.Contains("[Price]", sql);
        Assert.Contains("[unitMsr]", sql);
        Assert.Contains("[Usage]", sql);
        Assert.Contains("ORDER BY [p].[LineNum]", sql);
    }

    [Fact]
    public void Note_linked_to_another_document_translates()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoicePostService.LinkedToAnotherDocumentQuery(db, 139120, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[SapDocEntry] = @", sql);
        Assert.Contains("[Key] <> @", sql);
        Assert.Contains("[IsNfeReturn]", sql);
    }

    [Fact]
    public void Mother_note_of_the_remittance_translates()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoicePostService.MotherSapDocEntryQuery(db, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[SapDocEntry]", sql);
        Assert.Contains("[Key] = @", sql);
        Assert.Contains("[InvoiceStatus]", sql);
    }

    [Fact]
    public void Master_data_lookups_translate()
    {
        using var sap = SqlServer();

        var usages = SapPurchaseInvoiceReader.FreeOfChargeUsagesQuery(sap, [47, 56]).ToQueryString();
        var units = SapPurchaseInvoiceReader.InventoryUomsQuery(sap, ["SOJA", "MILHO"]).ToQueryString();

        Assert.Contains("[OUSG]", usages);
        Assert.Contains("[FreeChrgBP] = 'Y'", usages);
        Assert.Contains("[OITM]", units);
        Assert.Contains("[InvntryUom]", units);
    }

    [Fact]
    public void Purchase_invoice_draft_key_lookup_reads_opch_only()
    {
        using var sap = SqlServer();

        var sql = SapInvoiceDraftKeyLookup.PurchaseInvoicesByDraftKeyQuery(sap, 131430).ToQueryString();

        Assert.Contains("[OPCH]", sql);
        Assert.Contains("[draftKey] = @", sql);
        Assert.Contains("[CANCELED]", sql);
        Assert.DoesNotContain("[OINV]", sql);
        Assert.DoesNotContain("[ORIN]", sql);
    }

    private static AppDbContext AppSqlServer() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=.;Database=none;Trusted_Connection=True").Options);

    [Fact]
    public void Last_open_create_translates_with_the_closing_requests_as_not_exists()
    {
        using var db = AppSqlServer();

        var sql = SapDocumentRequestLog.OpenCreatesQuery(db, Guid.NewGuid(), SapRequestDocumentType.PurchaseInvoice)
            .Take(1).ToQueryString();

        Assert.Contains("[SAP_DOCUMENT_REQUESTS]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOT EXISTS", sql);
        Assert.Contains("[Reference] = ", sql);
        Assert.Contains("[Operation]", sql);
        Assert.Contains("ORDER BY", sql);
    }

    /// <summary>
    /// Task 9: os candidatos da limpeza de órfãos da nota de entrada conferem o "esboço atual" em PURCHASE_INVOICES e o
    /// ciclo fechado (DeleteDraft ou CancelInvoice Succeeded, regra de <c>OpenCreatesQuery</c>); os da venda/devolução
    /// seguem só em SALES_INVOICES.
    /// </summary>
    [Fact]
    public void Orphan_draft_candidates_translate_with_the_current_draft_checked_per_document_table()
    {
        using var db = AppSqlServer();
        var cutoff = new DateTime(2026, 12, 1, 9, 0, 0);

        var purchase = SapDraftOrphanCleaner.PurchaseCandidatesQuery(db, cutoff).ToQueryString();
        var sale = SapDraftOrphanCleaner.SaleCandidatesQuery(db, cutoff).ToQueryString();

        Assert.Contains("[SAP_DOCUMENT_REQUESTS]", purchase, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[PURCHASE_INVOICES]", purchase, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[SALES_INVOICES]", purchase, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[SapDraftEntry]", purchase);
        Assert.Contains("[Reference] = ", purchase);
        Assert.Contains("NOT EXISTS", purchase);
        Assert.Contains("ORDER BY", purchase);
        Assert.Contains("[SALES_INVOICES]", sale, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[PURCHASE_INVOICES]", sale, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOT EXISTS", sale);
    }

    [Fact]
    public void Last_request_of_a_reference_translates()
    {
        using var db = AppSqlServer();

        var sql = SapDocumentRequestLog.OfReferenceQuery(db, Guid.NewGuid(), SapRequestOperation.ConvertDraft,
            SapRequestDocumentType.PurchaseInvoice, "A1B2C3D4E5F6").Take(1).ToQueryString();

        Assert.Contains("[Reference] = @", sql);
        Assert.Contains("[DocumentKey] = @", sql);
        Assert.Contains("ORDER BY", sql);
    }

    /// <summary>Task 10: os Confirmados com nota no SAP que a rodada lê (e se alguma linha está sem o imposto do SAP).</summary>
    [Fact]
    public void Sync_confirmed_candidates_translate()
    {
        using var db = AppSqlServer();

        var all = SapPurchaseInvoiceSyncService.ConfirmedCandidatesQuery(db).ToQueryString();
        var one = SapPurchaseInvoiceSyncService.ConfirmedCandidatesQuery(db, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[SapDocEntry] IS NOT NULL", all);
        Assert.Contains("[SapTaxCode] IS NULL", all);
        Assert.Contains("[SapAdopted]", all);
        Assert.Contains("EXISTS", all);
        Assert.Contains("ORDER BY", all);
        Assert.Contains("[Key] = @", one);
    }

    /// <summary>Task 10: os Pendentes com ciclo aberto e pedido incerto (ou com nota) já assentado.</summary>
    [Fact]
    public void Sync_pending_candidates_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceSyncService.PendingCandidatesQuery(db, new DateTime(2026, 12, 1, 9, 0, 0)).ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[SAP_DOCUMENT_REQUESTS]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("COALESCE", sql);
        Assert.Contains("NOT EXISTS", sql);
        Assert.Contains("[SapDocEntry] IS NULL", sql);
    }

    /// <summary>Fatia 4 (Task 11b): as contra-notas Pendentes sem nota com ciclo aberto, que a rodada tenta adotar.</summary>
    [Fact]
    public void Sync_counter_note_pending_cycle_candidates_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceSyncService.CounterNotePendingCycleQuery(db, new DateTime(2026, 12, 1, 9, 0, 0))
            .ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[SAP_DOCUMENT_REQUESTS]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[ProducerInvoiceKey] IS NOT NULL", sql);
        Assert.Contains("[SapDocEntry] IS NULL", sql);
        Assert.Contains("COALESCE", sql);
        Assert.Contains("NOT EXISTS", sql);
    }

    /// <summary>Fatia 4 (Task 11): as contra-notas com nota no SAP que o ramo C da rodada acompanha.</summary>
    [Fact]
    public void Sync_counter_note_candidates_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceSyncService.CounterNoteCandidatesQuery(db).ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[ProducerInvoiceKey] IS NOT NULL", sql);
        Assert.Contains("[SapDocEntry] IS NOT NULL", sql);
        Assert.Contains("[NfeStatus] IN (", sql);
        Assert.Contains("[InvoiceStatus] IN (", sql);
        Assert.Contains("[NfeConfirmationError]", sql);
        Assert.Contains("[NfeAuthorizedAt]", sql);
        Assert.Contains("ORDER BY", sql);
    }

    /// <summary>Fatia 5 (Task 10): o ramo C inclui a devolução de compra, com a tabela da nota (ORPC) calculada no SQL.</summary>
    [Fact]
    public void Sync_counter_note_candidates_with_purchase_returns_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceSyncService.CounterNoteCandidatesQuery(db).ToQueryString();

        Assert.Contains("[IsNfeReturn]", sql);
        Assert.Contains("[InvoiceType]", sql);
        Assert.Contains("CASE", sql);
    }

    /// <summary>Fatia 5 (Task 10): devoluções Pendentes sem nota com ciclo aberto de tipo PurchaseReturn.</summary>
    [Fact]
    public void Sync_pending_cycle_candidates_with_purchase_returns_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceSyncService.CounterNotePendingCycleQuery(db, new DateTime(2026, 12, 1, 9, 0, 0))
            .ToQueryString();

        Assert.Contains("[IsNfeReturn]", sql);
        Assert.Contains("CASE", sql);
        Assert.Contains("[DocumentType]", sql);
        Assert.Contains("NOT EXISTS", sql);
    }

    /// <summary>Fatia 4 (Task 14): os "Cancelar NF-e" da contra-nota que a rodada continua.</summary>
    [Fact]
    public void Counter_note_open_cancellation_requests_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceCancelService.OpenRequestsQuery(db).ToQueryString();

        Assert.Contains("[SAP_DOCUMENT_REQUESTS]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[PURCHASE_INVOICES]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("JOIN", sql);
        Assert.Contains("[SapDocEntry] IS NOT NULL", sql);
        Assert.Contains("[InvoiceStatus] IN (", sql);
        Assert.Contains("[DocumentType] = ", sql);
    }

    /// <summary>Fatia 5 (Task 11): os "Cancelar NF-e" da devolução de compra que a rodada continua.</summary>
    [Fact]
    public void Purchase_return_open_cancellation_requests_translate()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceCancelService.OpenRequestsQuery(db, SapRequestDocumentType.PurchaseReturn).ToQueryString();

        Assert.Contains("JOIN", sql);
        Assert.Contains("[DocumentType] = ", sql);
    }

    /// <summary>Fatia 5 (Task 11): a devolução com nota no SAP também pega os arquivos fiscais pelo TaxPlus.</summary>
    [Fact]
    public void Fiscal_files_applies_to_counter_note_or_purchase_return_translates()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseInvoiceFiscalFilesService.AppliesToQuery(db.PurchaseInvoices, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[SapDocEntry] IS NOT NULL", sql);
        Assert.Contains("[ProducerInvoiceKey] IS NOT NULL", sql);
        Assert.Contains("[IsNfeReturn]", sql);
    }

    /// <summary>BE-T1b: a faixa do último erro confere se o documento já aponta a nota da efetivação incerta.</summary>
    [Fact]
    public void Document_points_to_note_lookup_translates()
    {
        using var db = AppSqlServer();

        var sql = SapDocumentRequestLog.PurchaseInvoicePointsToNoteQuery(db, Guid.NewGuid(), 139120).ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", sql);
        Assert.Contains("[SapDocEntry] = @", sql);
    }

    [Fact]
    public void Counter_note_queries_translate_to_sql_server()
    {
        using var sap = SqlServer();

        var group = SapPurchaseInvoiceReader.PartnerGroupQuery(sap, "F008055").ToQueryString();
        var withholding = SapPurchaseInvoiceReader.WithholdingQuery(sap, 139139).ToQueryString();
        var last = SapPurchaseInvoiceReader.LastCounterNoteQuery(sap, "F008055", [(short)44, (short)52]).ToQueryString();
        var active = SapPurchaseInvoiceReader.ActiveWithholdingCodesQuery(sap, ["E008", "E009"]).ToQueryString();
        var groups = SapIssuanceLookupService.SupplierGroupsQuery(sap).ToQueryString();
        var codes = SapIssuanceLookupService.WithholdingCodesQuery(sap).ToQueryString();

        Assert.Contains("[OCRD]", group);
        Assert.Contains("[GroupCode]", group);
        Assert.Contains("[PCH5]", withholding);
        Assert.Contains("[WTAmnt]", withholding);
        Assert.Contains("[OPCH]", last);
        Assert.Contains("[SeqCode]", last);
        Assert.Contains("[CANCELED]", last);
        // A coluna é smallint: sem CAST([SeqCode] AS int), que impediria o uso do índice na OPCH grande.
        // (o CAST dos parâmetros em smallint nos DECLARE é esperado; o que não pode é CAST da coluna.)
        Assert.DoesNotContain("CAST([", last);
        Assert.Contains("[SeqCode] IN (", last);
        Assert.Contains("[CANCELED] = 'N'", last);
        Assert.Contains("ORDER BY", last);
        Assert.Contains("DESC", last);
        Assert.Contains("[OWHT]", active);
        Assert.Contains("[OCRG]", groups);
        Assert.Contains("[OWHT]", codes);
    }


    /// <summary>GAC-1226 fatia 5: o último erro do Documento de Entrada lê os pedidos de mais de um tipo (IN) e ordena.</summary>
    [Fact]
    public void Last_error_request_query_over_several_types_translates()
    {
        using var db = AppSqlServer();

        var sql = SapDocumentRequestLog.OfDocumentQuery(db, Guid.NewGuid(),
            [SapRequestDocumentType.PurchaseInvoice, SapRequestDocumentType.PurchaseReturn]).Take(1).ToQueryString();

        Assert.Contains("[SAP_DOCUMENT_REQUESTS]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[DocumentType]", sql);
        Assert.Contains("@types", sql);
        Assert.Contains("[DocumentKey] = ", sql);
        Assert.Contains("ORDER BY", sql);
    }

    /// <summary>GAC-1226 fatia 5: cada leitura da nota de crédito de fornecedor e do saldo devolvido traduz para SQL Server.</summary>
    [Fact]
    public void Purchase_return_queries_translate_to_sql_server()
    {
        using var sap = SqlServer();

        var one = SapPurchaseInvoiceReader.CreditNoteByDocEntryQuery(sap, 1687).ToQueryString();
        var many = SapPurchaseInvoiceReader.CreditNotesByDocEntriesQuery(sap, [1, 2]).ToQueryString();
        var amounts = SapPurchaseInvoiceReader.CreditNoteLineAmountsQuery(sap, 9).ToQueryString();
        var lines = SapPurchaseInvoiceReader.CreditNoteLinesQuery(sap, 9).ToQueryString();
        var taxes = SapPurchaseInvoiceReader.CreditNoteLineTaxesQuery(sap, 9).ToQueryString();
        var withholding = SapPurchaseInvoiceReader.CreditNoteWithholdingQuery(sap, 9).ToQueryString();
        var baseLines = SapPurchaseInvoiceReader.BaseLinesQuery(sap, 139151).ToQueryString();
        var returned = SapPurchaseInvoiceReader.ReturnedInSapQuery(sap, 139151, [1, 2]).ToQueryString();

        Assert.Contains("[ORPC]", one);
        Assert.Contains("[DocEntry] = @", one);
        Assert.Contains("[ORPC]", many);
        Assert.Contains("[RPC1]", amounts);
        Assert.Contains("[RPC1]", lines);
        Assert.Contains("[CSTfPIS]", lines);
        Assert.Contains("[CSTfCOFINS]", lines);
        Assert.Contains("[RPC4]", taxes);
        Assert.Contains("[OSTT]", taxes);
        Assert.Contains("[RPC5]", withholding);
        Assert.Contains("[WTAmnt]", withholding);
        Assert.Contains("[PCH1]", baseLines);
        Assert.Contains("[Usage]", baseLines);
        Assert.Contains("[RPC1]", returned);
        Assert.Contains("[ORPC]", returned);
        Assert.Contains("[BaseType] = 18", returned);
        Assert.Contains("[CANCELED] = 'N'", returned);
        Assert.Contains("NOT", returned); // exclusão das devoluções do Siagro
    }

    /// <summary>GAC-1226 fatia 5: o esboço da devolução é procurado em ORPC pelo draftKey.</summary>
    [Fact]
    public void Credit_note_draft_key_lookup_translates()
    {
        using var sap = SqlServer();

        var sql = SapInvoiceDraftKeyLookup.PurchaseCreditNotesByDraftKeyQuery(sap, 321).ToQueryString();

        Assert.Contains("[ORPC]", sql);
        Assert.Contains("[draftKey] = @", sql);
    }

    [Fact]
    public void Purchase_return_origin_in_sap_query_translates()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=model-inspection-only;Database=none").Options);

        var sql = PurchaseInvoiceSapTracking.OriginInSapQuery(db.PurchaseInvoices, Guid.NewGuid()).ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", sql);
        Assert.Contains("[Key] = @", sql);
        Assert.Contains("[SapDocEntry] IS NOT NULL", sql);
    }

    /// <summary>Fatia 5 (Task 6): as ORPC das devoluções do Siagro (ficam fora do devolvido no SAP por fora).</summary>
    [Fact]
    public void Siagro_purchase_return_credit_notes_query_translates()
    {
        using var db = AppSqlServer();

        var sql = SapPurchaseReturnBalance.SiagroCreditNotesQuery(db.PurchaseInvoices, Guid.NewGuid(), Guid.NewGuid())
            .ToQueryString();

        Assert.Contains("[PURCHASE_INVOICES]", sql);
        Assert.Contains("[PurchaseInvoiceOriginKey] = @", sql);
        Assert.Contains("[SapDocEntry] IS NOT NULL", sql);
        Assert.Contains("[IsNfeReturn]", sql);
    }
}
