using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Confirmar o Documento de Entrada acompanhado em SAPB1 lança a nota do fornecedor no SAP (GAC-1226 fatia 3, spec §6.2):
/// esboço, conferência do total, efetivação e leitura de volta do imposto — e as recusas definitivas, que deixam o
/// documento Pendente sem nada gravado no Siagro. Fora do alcance, o Confirmar continua exatamente como antes.
/// </summary>
public class PurchaseInvoicesConfirmSapTests
{
    private static string Duplicate(int docNum) =>
        string.Format(SapPurchaseInvoicePostService.DuplicateMessage, Number, Series, docNum);

    [Fact]
    public async Task Confirm_posts_one_purchase_invoice_and_stores_number_and_taxes()
    {
        var s = await CreateAsync();

        await s.ConfirmAsync();

        var created = Assert.Single(s.Sap.CreatedDrafts);
        Assert.Equal("oPurchaseInvoices", created.DocObjectCode);
        Assert.Equal(new[] { DraftEntry }, s.Sap.ConvertedDrafts);
        Assert.Empty(s.Sap.DeletedDrafts);

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal((DraftEntry, DocEntry, DocNum), (saved.SapDraftEntry, saved.SapDocEntry, saved.SapDocNum));
        Assert.Null(saved.SapPendingReason);

        var line = Assert.Single(saved.Items);
        Assert.Equal(("1102", "1102-F01"), (line.Cfop, line.SapTaxCode));
        Assert.Equal(("00", (byte?)0, "50", "50"), (line.CstIcms, line.GoodsOrigin, line.CstPis, line.CstCofins));
        Assert.Equal((1500m, 12m, 180m), (line.IcmsBase, line.IcmsRate, line.IcmsValue));
        Assert.Equal((1500m, 1.65m, 24.75m), (line.PisBase, line.PisRate, line.PisValue));
        Assert.Equal((1500m, 7.6m, 114m), (line.CofinsBase, line.CofinsRate, line.CofinsValue));

        var requests = await s.RequestsAsync();
        Assert.Equal(new[] { SapRequestOperation.CreateDraft, SapRequestOperation.ConvertDraft },
            requests.Select(r => r.Operation));
        Assert.All(requests, r => Assert.Equal(SapRequestStatus.Succeeded, r.Status));
        Assert.All(requests, r => Assert.Equal(SapRequestDocumentType.PurchaseInvoice, r.DocumentType));
        Assert.Equal((DraftEntry, (int?)DocEntry), (requests[1].SapDraftEntry, requests[1].SapDocEntry));

        Assert.Equal((1, 1, 0), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
        Assert.Equal((1, 0), (s.Lock.LockAttempts, s.Lock.LocksHeld));
    }

    [Fact]
    public async Task Confirm_finds_the_converted_note_through_the_purchase_invoices_reference_lookup()
    {
        var s = await CreateAsync();

        await s.ConfirmAsync();

        // A nota da efetivação (204 sem corpo) é achada pela referência na entidade PurchaseInvoices — o braço de nota
        // de entrada do núcleo — e não pelas buscas da venda.
        Assert.True(s.Sap.PurchaseInvoiceLookups >= 1);
        Assert.Equal(0, s.Sap.InvoiceLookups);
        Assert.Equal(0, s.Sap.CreditMemoLookups);
    }

    [Fact]
    public async Task Free_of_charge_shipment_confirms_with_zero_total()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.Items.Single().UsageCode = FreeOfChargeUsage);
        s.ProgramPosting(docTotal: 0m);

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(FreeOfChargeUsage, (int?)Assert.Single(s.Sap.CreatedDrafts).DocumentLines.Single().Usage);
    }

    // ---------- Anti-objetivo: a nota que já está no SAP nunca vira uma segunda ----------

    [Fact]
    public async Task Note_already_typed_in_sap_is_refused_and_nothing_is_created()
    {
        var s = await CreateAsync();
        s.AddNote(139000, 4900);
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(Duplicate(4900), e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal(0, s.Counting.Begins);
    }

    [Theory]
    [InlineData("Y")]
    [InlineData("C")]
    public async Task Cancelled_note_and_reversal_row_are_not_duplicates(string canceled)
    {
        var s = await CreateAsync();
        s.AddNote(139000, 4900, canceled);
        await s.SapDb.SaveChangesAsync();

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Null(saved.SapPendingReason);
    }

    [Fact]
    public async Task Note_of_another_supplier_number_or_series_is_not_a_duplicate()
    {
        var s = await CreateAsync();
        s.AddNote(139001, 4901, cardCode: "F-OUTRO");
        s.AddNote(139002, 4902, number: 992116);
        s.AddNote(139003, 4903, series: "8");
        await s.SapDb.SaveChangesAsync();

        await s.ConfirmAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync()).InvoiceStatus);
    }

    // ---------- a mesma chave de acesso com número, série ou modelo diferentes no SAP ----------

    private static readonly string DocumentKey = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, Number);

    [Theory]
    [InlineData(992115, "8", "39")]
    [InlineData(992116, "007", "39")]
    [InlineData(992115, "007", "1")]
    public async Task Live_note_with_the_same_access_key_is_refused_whatever_its_number_series_or_model(int number,
        string series, string model)
    {
        var s = await CreateAsync();
        s.AddNote(139000, 4900, number: number, series: series, accessKey: DocumentKey);
        s.SapDb.SapPurchaseInvoices.Local.Single(n => n.DocEntry == 139000).Model = model;
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        // O número e a série da mensagem são os do documento; o da nota de entrada é o do SAP.
        Assert.Equal(Duplicate(4900), e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Empty(await s.RequestsAsync());
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task Note_found_by_number_and_by_access_key_is_listed_once()
    {
        var s = await CreateAsync();
        s.AddNote(139000, 4900, accessKey: DocumentKey);
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(Duplicate(4900), e.Message);
    }

    [Theory]
    [InlineData("Y", PurchaseNfeTestSeed.Supplier)]
    [InlineData("N", "F-OUTRO")]
    public async Task Cancelled_or_other_supplier_note_with_the_same_access_key_is_not_a_duplicate(string canceled, string cardCode)
    {
        var s = await CreateAsync();
        s.AddNote(139000, 4900, canceled, cardCode: cardCode, series: "8", accessKey: DocumentKey);
        await s.SapDb.SaveChangesAsync();

        await s.ConfirmAsync();

        Assert.Equal((int?)DocEntry, (await s.LoadAsync()).SapDocEntry);
    }

    /// <summary>Sem chave, a recusa é a de sempre (antes da duplicidade) e a procura pela chave nem acontece.</summary>
    [Fact]
    public async Task Document_without_access_key_is_refused_as_before_without_searching_by_key()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.ChaveNFe = null);
        s.AddNote(139000, 4900, series: "8", accessKey: "");
        await s.SapDb.SaveChangesAsync();
        var reader = new KeyLookupReader(s, addOnCall: 0);
        var document = await s.LoadAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service(reader).EnsureCanPostAsync(document, document.Items.ToList()));

        Assert.Equal(SapPurchaseInvoicePostingRules.MissingTaxDocumentMessage, e.Message);
        Assert.Equal(0, reader.KeyCalls);
    }

    [Fact]
    public async Task Note_with_the_same_access_key_typed_before_the_convert_deletes_the_draft_and_refuses()
    {
        var s = await CreateAsync();
        var reader = new KeyLookupReader(s, addOnCall: 2);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync(s.Service(reader)));

        Assert.Equal(Duplicate(4900), e.Message);
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(new[] { DraftEntry }, s.Sap.DeletedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
    }

    // ---------- Review Focus 2: nota digitada no SAP entre a conferência e a efetivação ----------

    [Fact]
    public async Task Note_typed_in_sap_between_check_and_convert_deletes_the_draft_and_refuses()
    {
        var s = await CreateAsync();
        var reader = new SecondCallFindsNoteReader(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync(s.Service(reader)));

        Assert.Equal(Duplicate(4900), e.Message);
        Assert.Equal(2, reader.SupplierNoteCalls);
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(new[] { DraftEntry }, s.Sap.DeletedDrafts);
        await s.AssertNothingPostedInSiagroAsync();

        var requests = await s.RequestsAsync();
        Assert.Equal(new[] { SapRequestOperation.CreateDraft, SapRequestOperation.DeleteDraft },
            requests.Select(r => r.Operation));
        Assert.All(requests, r => Assert.Equal(DraftEntry, r.SapDraftEntry));
        Assert.Equal(SapRequestStatus.Succeeded, requests[1].Status);
        Assert.Equal(1, s.Counting.Rollbacks);
    }

    [Fact]
    public async Task Second_live_note_after_posting_confirms_with_visible_warning()
    {
        var s = await CreateAsync();
        var convert = s.Sap.BeforeConvert!;
        s.Sap.BeforeConvert = draft =>
        {
            // Tarde demais para a reconferência (feita logo antes da efetivação): alguém lançou a mesma nota à mão.
            s.AddNote(139200, 5100);
            convert(draft);
        };

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry, (int?)DocNum),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.SapDocNum));
        Assert.StartsWith("Há mais de uma nota de entrada viva", saved.SapPendingReason);
        Assert.Equal(string.Format(SapPurchaseInvoicePostService.TwoLiveNotesMessage, Number, Series, DocNum, 5100),
            saved.SapPendingReason);
        Assert.NotNull(saved.SapPendingAt);
    }

    // ---------- Recusas definitivas ----------

    [Fact]
    public async Task Total_mismatch_deletes_the_draft_and_refuses_with_both_values()
    {
        var s = await CreateAsync();
        s.ProgramPosting(docTotal: 1400m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoiceTotalCheck.MismatchMessage, 1400m, 1500m), e.Message);
        Assert.Equal(new[] { DraftEntry }, s.Sap.DeletedDrafts);
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();

        var create = Assert.Single(await s.RequestsAsync());
        Assert.Equal((SapRequestOperation.CreateDraft, SapRequestStatus.Failed), (create.Operation, create.Status));
        Assert.Equal(e.Message, create.LastError);
        Assert.Equal(e.Message, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task Total_mismatch_with_the_delete_failing_leaves_the_draft_for_the_orphan_cleanup()
    {
        var s = await CreateAsync();
        s.ProgramPosting(docTotal: 1400m);
        s.Sap.FailDeleteEntries.Add(DraftEntry);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoiceTotalCheck.MismatchMessage, 1400m, 1500m), e.Message);
        var create = Assert.Single(await s.RequestsAsync());
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DraftEntry), (create.Status, create.SapDraftEntry));
        Assert.StartsWith(e.Message, create.LastError);
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task Sap_refusal_on_create_keeps_pending_and_shows_the_sap_message()
    {
        var s = await CreateAsync();
        const string refusal = "Período contábil bloqueado [OPCH.DocDate]";
        s.Sap.FailCreateWith = new DefaultException(refusal);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(refusal, e.Message);
        Assert.Equal(refusal, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(SapRequestStatus.Failed, Assert.Single(await s.RequestsAsync()).Status);
        await s.AssertNothingPostedInSiagroAsync();
        Assert.Equal(1, s.Counting.Rollbacks);
    }

    [Fact]
    public async Task Sap_refusal_on_convert_keeps_pending_and_deletes_the_draft()
    {
        var s = await CreateAsync();
        const string refusal = "Data de lançamento fora do período permitido [OPCH.DocDate]";
        s.Sap.FailConvertWith = new DefaultException(refusal);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(refusal, e.Message);
        Assert.Equal(new[] { DraftEntry }, s.Sap.DeletedDrafts);
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
        // A faixa do documento mostra a recusa do SAP (pedido de efetivação Failed, o mais recente).
        Assert.Equal(refusal, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        var requests = await s.RequestsAsync();
        Assert.Equal((SapRequestOperation.ConvertDraft, SapRequestStatus.Failed), (requests[^1].Operation, requests[^1].Status));
    }

    [Fact]
    public async Task Sap_unanswered_create_is_unknown_and_never_failed()
    {
        var s = await CreateAsync();
        s.Sap.FailCreateWith = new SiagroB1.Domain.Exceptions.SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        // Task 7: nada achado pela referência depois do timeout → a mensagem própria da criação incerta.
        Assert.Equal(SapPurchaseInvoicePostService.CreateUnconfirmedMessage, e.Message);
        var create = Assert.Single(await s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Unknown, create.Status);
        // BR-C1b: só a mensagem de negócio no pedido (a faixa do documento), nunca o texto técnico da exceção.
        Assert.Equal(SapPurchaseInvoicePostService.CreateUnconfirmedMessage, create.LastError);
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Theory]
    [InlineData("future")]
    [InlineData("charges")]
    [InlineData("unit")]
    [InlineData("unknown-item")]
    [InlineData("key")]
    [InlineData("incomplete")]
    public async Task Each_posting_rule_refusal_reaches_the_user_before_anything_is_created(string rule)
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d =>
        {
            var line = d.Items.Single();
            switch (rule)
            {
                case "future": d.IssueDate = new DateTime(2026, 12, 2); break;
                case "charges": line.FreightValue = 10m; break;
                case "unit": line.UnitOfMeasureCode = "TON"; break;
                case "unknown-item": line.ItemCode = "SOJA"; break;
                case "key": d.ChaveNFe = SapPurchaseInvoiceTestData.Key("11222333000181", Series, Number); break;
                default: line.UsageCode = null; break;
            }
        });

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(rule switch
        {
            "future" => string.Format(SapPurchaseInvoicePostingRules.FutureIssueDateMessage, new DateTime(2026, 12, 2)),
            "charges" => SapPurchaseInvoicePostingRules.LineChargesMessage,
            "unit" => string.Format(SapPurchaseInvoicePostingRules.UnitMismatchMessage, 1, "TRIGO", "TON", "KG"),
            "unknown-item" => string.Format(SapPurchaseInvoicePostingRules.UnknownItemMessage, 1, "SOJA"),
            "key" => "A chave é de outro emitente: o CNPJ/CPF não é o do fornecedor.",
            _ => string.Format(SapPurchaseInvoicePostingRules.IncompleteLineMessage, 1),
        }, e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Equal(0, s.Counting.Begins);
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task Write_blocked_refuses_before_any_read_or_write()
    {
        var s = await CreateAsync();
        s.Options = s.Options with { Password = null };
        var reader = new CountingReader(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync(s.Service(reader)));

        Assert.Equal(s.Options.WriteBlockReason, e.Message);
        Assert.Equal(0, reader.Calls);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Empty(await s.RequestsAsync());
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task Sap_database_unreadable_refuses_before_anything_is_created()
    {
        var s = await CreateAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.ConfirmAsync(s.Service(new FailingSupplierNoteReader(s))));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task Tax_read_failure_still_confirms_with_warning()
    {
        var s = await CreateAsync();

        await s.ConfirmAsync(s.Service(new FailingTaxReader(s)));

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, saved.SapPendingReason);
        Assert.Null(saved.Items.Single().SapTaxCode);
        Assert.All(await s.RequestsAsync(), r => Assert.Equal(SapRequestStatus.Succeeded, r.Status));
    }

    [Fact]
    public async Task Sap_line_that_does_not_match_still_confirms_with_warning_and_writes_no_tax()
    {
        var s = await CreateAsync();
        s.Sap.BeforeConvert = draft =>
        {
            s.AddNote(DocEntry, DocNum, draftKey: draft);
            s.AddLine(DocEntry, 0, "MILHO", 1500m);
            s.SapDb.SaveChanges();
        };

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, saved.SapPendingReason);
        Assert.Null(saved.Items.Single().SapTaxCode);
    }

    // ---------- Invariantes da revisão da Task 5 ----------

    [Fact]
    public async Task Cancelled_note_of_the_draft_is_never_the_note_of_the_document()
    {
        var s = await CreateAsync();
        // O esboço já virou uma nota que foi cancelada no SAP: o núcleo a devolve pelo draftKey (a única), sem efetivar.
        s.AddNote(139300, 5200, canceled: "Y", draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.CancelledNoteMessage, 5200), e.Message);
        Assert.Empty(s.Sap.ConvertedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal(SapRequestStatus.Failed, conversion.Status);
    }

    [Fact]
    public async Task Draft_converted_behind_our_back_is_never_deleted_on_a_total_mismatch()
    {
        var s = await CreateAsync();
        s.ProgramPosting(docTotal: 1400m);
        // Alguém efetivou o esboço no SAP antes de o Siagro apagá-lo: a nota aparece pelo draftKey.
        s.Sap.DraftFactory = draft =>
        {
            s.AddNote(139400, 5300, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
            return s.Sap.NextDraft!;
        };

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        Assert.Empty(s.Sap.DeletedDrafts);
        await s.AssertNothingPostedInSiagroAsync();
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)139400), (conversion.Status, conversion.SapDocEntry));
    }

    [Fact]
    public async Task Draft_converted_between_the_check_and_the_delete_is_recorded_as_unknown()
    {
        var s = await CreateAsync();
        s.ProgramPosting(docTotal: 1400m);
        s.Sap.AfterDelete = () =>
        {
            // O SAP apaga até esboço já efetivado (204): a nota só aparece depois do DELETE.
            s.AddNote(139400, 5300, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
        };

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.UnconfirmedMessage, e.Message);
        await s.AssertNothingPostedInSiagroAsync();
        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)139400), (conversion.Status, conversion.SapDocEntry));
    }

    [Fact]
    public async Task Siagro_save_failure_after_posting_leaves_the_conversion_unknown_with_the_note()
    {
        var s = await CreateAsync();
        var failing = new FailOnSaveErp(s.Service());

        // Revisão da Task 6: a nota já lançada troca a exceção crua pela mensagem de negócio.
        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync(failing));

        Assert.Equal(SapPurchaseInvoicePostService.SaveFailedMessage, e.Message);

        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (conversion.Status, conversion.SapDocEntry));
        Assert.Equal(SapPurchaseInvoicePostService.SaveFailedMessage, conversion.LastError);
        Assert.Equal(1, s.Counting.Rollbacks);
    }

    // ---------- adoção da nota que o fiscal lançou (GAC-1226 A2) ----------

    private static PurchaseInvoicesConfirmService AdoptingConfirm(PurchaseInvoiceSapScenario s,
        IAccountingPostingService? accounting = null) =>
        TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(), accounting: accounting,
            erpDocument: s.Service());

    [Fact]
    public async Task ConfirmAdopted_runs_coverage_activation_and_accounting_effects()
    {
        var s = await CreateAsync();
        var line = (await s.LoadAsync()).Items.Single();
        s.Db.Context.FiscalCoverageLinks.Add(new Domain.Entities.FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key,
            PurchaseContractKey = Guid.NewGuid(), Quantity = 1000m, Amount = 1500m, Status = FiscalCoverageStatus.Pending,
            CreatedBy = "teste",
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        var accounting = new RecordingAccounting();

        await AdoptingConfirm(s, accounting).ConfirmAdoptedAsync(s.Key, 700, 4001, "ana");

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, "ana", (int?)700, (int?)4001, true),
            (saved.InvoiceStatus, saved.ApprovedBy, saved.SapDocEntry, saved.SapDocNum, saved.SapAdopted));
        Assert.Equal(FiscalCoverageStatus.Active, s.Db.Context.FiscalCoverageLinks.Single().Status);
        Assert.Equal(["650", "660"], accounting.Posted);

        // Quem chama já detém a trava, e nada é lançado nem consultado no SAP.
        Assert.Equal(0, s.Lock.LockAttempts);
        Assert.Equal((0, 0), (s.Sap.CreateAttempts, s.Sap.PurchaseInvoiceLookups));
        Assert.Empty(await s.RequestsAsync());
    }

    [Theory]
    [InlineData(InvoiceStatus.Confirmed)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task ConfirmAdopted_refuses_non_pending(InvoiceStatus status)
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.InvoiceStatus = status);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            AdoptingConfirm(s).ConfirmAdoptedAsync(s.Key, 700, 4001, "ana"));

        Assert.Equal("Somente documento pendente pode ser confirmado.", e.Message);
        Assert.Null((await s.LoadAsync()).SapDocEntry);
    }

    [Fact]
    public async Task ConfirmAdopted_refuses_closed_fiscal_month()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.Items.Single().MovesFiscalInventory = true);
        s.Db.Context.FiscalStockPeriods.Add(new Domain.Entities.FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed });
        await s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            AdoptingConfirm(s).ConfirmAdoptedAsync(s.Key, 700, 4001, "ana"));

        Assert.StartsWith("O estoque fiscal de 11/2026 da filial 01 está fechado.", e.Message);
        await s.AssertNothingPostedInSiagroAsync();
    }

    [Fact]
    public async Task ConfirmAdopted_refuses_note_of_another_document()
    {
        var s = await CreateAsync();
        s.Db.Context.PurchaseInvoices.Add(new Domain.Entities.PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "F-SP", InvoiceNumber = "DE000900", SapDocEntry = 700,
            InvoiceStatus = InvoiceStatus.Confirmed,
        });
        await s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            AdoptingConfirm(s).ConfirmAdoptedAsync(s.Key, 700, 4001, "ana"));

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.NoteOfAnotherDocumentMessage, 4001, "DE000900"), e.Message);
        await s.AssertNothingPostedInSiagroAsync();
    }

    private sealed class RecordingAccounting : IAccountingPostingService
    {
        public List<string> Posted { get; } = [];

        public Task<Domain.Entities.JournalEntry?> PostAsync(string code, PostingContext context, string user,
            CancellationToken ct = default)
        {
            Posted.Add(code);
            return Task.FromResult<Domain.Entities.JournalEntry?>(null);
        }

        public Task<Domain.Entities.JournalEntry?> PostReversalAsync(string code, PostingContext context, string originalEvent,
            string user, CancellationToken ct = default) => Task.FromResult<Domain.Entities.JournalEntry?>(null);
    }

    // ---------- Anti-objetivo: nada muda fora do alcance ----------

    [Theory]
    [InlineData("own")]
    [InlineData("cte")]
    [InlineData("return")]
    [InlineData("branch-off")]
    [InlineData("other-company")]
    [InlineData("no-warehouse")]
    [InlineData("standalone-null")]
    public async Task Untracked_documents_confirm_as_today_without_sap_or_transaction(string variant)
    {
        var s = await CreateAsync();
        IPurchaseInvoiceErpDocument erp = s.Service();
        switch (variant)
        {
            case "own":
                await s.UpdateAsync(d => d.IssuerType = DocumentIssuerType.Own);
                break;
            case "cte":
                await s.UpdateAsync(d =>
                {
                    d.TaxDocumentKind = TaxDocumentKind.Cte;
                    d.ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, Number, model: "57");
                    d.FreightStartState = "SP";
                    d.FreightEndState = "PR";
                    d.FreightPayerTaxId = "12345678000195";
                });
                break;
            case "return":
                await s.UpdateAsync(d => d.InvoiceType = PurchaseInvoiceType.Return);
                break;
            case "branch-off":
                s.Db.Context.Branchs.Single(b => b.Code == "01").IssuesNfe = false;
                await s.Db.SaveChangesAsync();
                break;
            case "no-warehouse":
                s.Db.Context.Branchs.Single(b => b.Code == "01").SapWarehouseCode = "";
                await s.Db.SaveChangesAsync();
                break;
            case "other-company":
                erp = new SapPurchaseInvoicePostService(s.Counting,
                    new Services.Taxes.NfeIssuanceGate(s.Db, Support.TaxTestServices.Config("SAPB1"),
                        new Support.FakeCompanyContext("0002"), new Support.FakeCompanyCatalog { DefaultCompanyCode = "0001" }),
                    s.Sap, s.Log, s.Options, new SapPurchaseInvoiceReader(s.SapDb), Support.PurchaseNfeTestSeed.Partners(), s.Lock,
                    s.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<SapPurchaseInvoicePostService>.Instance);
                break;
            default:
                s.Erp = "STANDALONE";
                erp = new NullPurchaseInvoiceErpDocument();
                break;
        }
        s.Db.Context.ChangeTracker.Clear();

        await s.ConfirmAsync(erp);

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Equal(0, s.Counting.Begins);
        Assert.Empty(await s.RequestsAsync());
    }

    /// <summary>
    /// Complementos fora do alcance (em SAPB1 o de ICMS nem existe e o de valor exige contrato na linha): com a porta SAP,
    /// o Confirmar dá exatamente o mesmo resultado que sem ela — sem SAP e sem transação.
    /// </summary>
    [Theory]
    [InlineData(PurchaseInvoiceType.ValueComplement)]
    [InlineData(PurchaseInvoiceType.IcmsComplement)]
    public async Task Complements_get_the_same_outcome_with_and_without_the_sap_port(PurchaseInvoiceType type)
    {
        async Task<(string? Error, PurchaseInvoiceSapScenario Scenario)> RunAsync(bool withPort)
        {
            var s = await CreateAsync();
            await s.UpdateAsync(d => d.InvoiceType = type);
            var confirm = Support.TaxTestServices.PurchaseConfirm(s.Db, s.Erp, Support.PurchaseNfeTestSeed.Partners(),
                erpDocument: withPort ? s.Service() : null, confirmDb: s.Counting);
            try
            {
                await confirm.ExecuteAsync(s.Key, "tester");
                return (null, s);
            }
            catch (DefaultException e)
            {
                return (e.Message, s);
            }
        }

        var (withoutPort, _) = await RunAsync(false);
        var (withPort, scenario) = await RunAsync(true);

        Assert.Equal(withoutPort, withPort);
        Assert.Equal(0, scenario.Sap.CreateAttempts);
        Assert.Equal(0, scenario.Counting.Begins);
        Assert.Empty(await scenario.RequestsAsync());
    }

    // ---------- leitores e portas de teste ----------

    /// <summary>Nenhuma nota na primeira procura de duplicidade; a nota digitada à mão na segunda.</summary>
    private sealed class SecondCallFindsNoteReader(PurchaseInvoiceSapScenario s) : SapPurchaseInvoiceReader(s.SapDb)
    {
        public int SupplierNoteCalls { get; private set; }

        public override async Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindLiveBySupplierNoteAsync(string cardCode,
            int number, string series, CancellationToken ct = default)
        {
            if (++SupplierNoteCalls == 2)
            {
                s.AddNote(139000, 4900);
                await s.SapDb.SaveChangesAsync(ct);
            }
            return await base.FindLiveBySupplierNoteAsync(cardCode, number, series, ct);
        }
    }

    /// <summary>
    /// Conta as procuras pela chave; na de número <paramref name="addOnCall"/> a nota (outra série) já foi digitada à mão.
    /// </summary>
    private sealed class KeyLookupReader(PurchaseInvoiceSapScenario s, int addOnCall) : SapPurchaseInvoiceReader(s.SapDb)
    {
        public int KeyCalls { get; private set; }

        public override async Task<IReadOnlyList<SapPurchaseInvoiceRef>> AllLiveByAccessKeyAsync(string cardCode,
            string accessKey, CancellationToken ct = default)
        {
            if (++KeyCalls == addOnCall)
            {
                s.AddNote(139000, 4900, series: "8", accessKey: DocumentKey);
                await s.SapDb.SaveChangesAsync(ct);
            }
            return await base.AllLiveByAccessKeyAsync(cardCode, accessKey, ct);
        }
    }

    private sealed class CountingReader(PurchaseInvoiceSapScenario s) : SapPurchaseInvoiceReader(s.SapDb)
    {
        public int Calls { get; private set; }

        public override Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindLiveBySupplierNoteAsync(string cardCode, int number,
            string series, CancellationToken ct = default)
        {
            Calls++;
            return base.FindLiveBySupplierNoteAsync(cardCode, number, series, ct);
        }

        public override Task<IReadOnlyDictionary<string, string?>> InventoryUomsAsync(IReadOnlyCollection<string> itemCodes,
            CancellationToken ct = default)
        {
            Calls++;
            return base.InventoryUomsAsync(itemCodes, ct);
        }
    }

    private sealed class FailingSupplierNoteReader(PurchaseInvoiceSapScenario s) : SapPurchaseInvoiceReader(s.SapDb)
    {
        public override Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindLiveBySupplierNoteAsync(string cardCode, int number,
            string series, CancellationToken ct = default) => throw new TimeoutException("SAP lento");
    }

    private sealed class FailingTaxReader(PurchaseInvoiceSapScenario s) : SapPurchaseInvoiceReader(s.SapDb)
    {
        public override Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(int docEntry,
            CancellationToken ct = default) => throw new TimeoutException("SAP lento");
    }

    /// <summary>A porta SAP de verdade, mas a gravação do Siagro "falha" logo depois do lançamento.</summary>
    private sealed class FailOnSaveErp(IPurchaseInvoiceErpDocument inner) : IPurchaseInvoiceErpDocument
    {
        public Task<IAsyncDisposable?> LockAsync(Guid key) => inner.LockAsync(key);
        public Task<bool> PostsOnConfirmAsync(Domain.Entities.PurchaseInvoice invoice) => inner.PostsOnConfirmAsync(invoice);

        public Task EnsureCanPostAsync(Domain.Entities.PurchaseInvoice invoice,
            IReadOnlyList<Domain.Entities.PurchaseInvoiceItem> lines, bool adoptOnly = false) =>
            inner.EnsureCanPostAsync(invoice, lines, adoptOnly);

        public async Task PostAsync(Domain.Entities.PurchaseInvoice invoice,
            IReadOnlyList<Domain.Entities.PurchaseInvoiceItem> lines, string userName, bool adoptOnly = false)
        {
            await inner.PostAsync(invoice, lines, userName, adoptOnly);
            throw new InvalidOperationException("queda antes do commit");
        }

        public Task PostSavedAsync(Domain.Entities.PurchaseInvoice invoice) => inner.PostSavedAsync(invoice);

        public Task<bool> PostNotSavedAsync(Domain.Entities.PurchaseInvoice invoice, Exception failure) =>
            inner.PostNotSavedAsync(invoice, failure);

        public Task CancelAsync(Domain.Entities.PurchaseInvoice invoice, string userName) => inner.CancelAsync(invoice, userName);

        public Task CancelNotSavedAsync(Domain.Entities.PurchaseInvoice invoice, Exception failure) =>
            inner.CancelNotSavedAsync(invoice, failure);

        public Task DeleteLeftoverDraftAsync(Domain.Entities.PurchaseInvoice invoice, string userName) =>
            inner.DeleteLeftoverDraftAsync(invoice, userName);

        public Task CancelLeftoverAsync(Domain.Entities.PurchaseInvoice invoice, string userName) =>
            inner.CancelLeftoverAsync(invoice, userName);
    }
}
