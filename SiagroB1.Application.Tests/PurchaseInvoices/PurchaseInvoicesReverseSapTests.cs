using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Estornar o Documento de Entrada acompanhado em SAPB1 (GAC-1226 fatia 3, Task 8, spec §6.3): todas as regras do Siagro
/// antes; por último, dentro da transação e debaixo da trava do documento, o cancelamento da nota no SAP; o documento volta
/// a Pendente sem os campos do SAP. Anti-objetivo: o SAP recusar e o Siagro já ter desfeito alguma coisa.
/// </summary>
public class PurchaseInvoicesReverseSapTests
{
    private const int SecondDraftEntry = 131431;
    private const int SecondDocEntry = 139121;
    private const int SecondDocNum = 5002;
    private const int ThirdDraftEntry = 131432;
    private const int ThirdDocEntry = 139122;
    private const int ThirdDocNum = 5003;

    private static SapResultUnknownException Timeout() => new("O SAP não respondeu a tempo.");

    /// <summary>Documento confirmado pela porta SAP (nota 139120), relógio na hora real (os pedidos usam <c>DateTime.Now</c>).</summary>
    internal static async Task<PurchaseInvoiceSapScenario> ConfirmedAsync()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await s.ConfirmAsync();
        s.Db.Context.ChangeTracker.Clear();
        Assert.Equal(DocEntry, (await s.LoadAsync()).SapDocEntry);
        return s;
    }

    internal static async Task AssertBackToPendingWithoutSapFieldsAsync(PurchaseInvoiceSapScenario s,
        InvoiceStatus expected = InvoiceStatus.Pending)
    {
        var saved = await s.LoadAsync();
        Assert.Equal(expected, saved.InvoiceStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Null(saved.SapDraftEntry);
        Assert.Null(saved.SapDocNum);
        Assert.Null(saved.SapPendingReason);
        var line = saved.Items.Single();
        Assert.Null(line.SapTaxCode);
        Assert.Null(line.Cfop);
        Assert.Null(line.CstIcms);
        Assert.Equal((0m, 0m, 0m), (line.IcmsBase, line.IcmsValue, line.PisValue + line.CofinsValue));
        // Quantidade e preço são do Siagro e ficam.
        Assert.Equal((1000m, 1.5m), (line.Quantity, line.UnitPrice));
    }

    internal static async Task AssertStillConfirmedAsync(PurchaseInvoiceSapScenario s)
    {
        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(DocEntry, saved.SapDocEntry);
        Assert.Equal(DocNum, saved.SapDocNum);
        Assert.Equal("1102", saved.Items.Single().Cfop);
    }

    private static async Task<SapDocumentRequest> CancelRequestAsync(PurchaseInvoiceSapScenario s) =>
        (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.CancelInvoice);

    private static async Task<string> CreateReferenceAsync(PurchaseInvoiceSapScenario s) =>
        (await s.RequestsAsync()).First(r => r.Operation == SapRequestOperation.CreateDraft).Reference;

    // ---------- caminho feliz ----------

    [Fact]
    public async Task Reverse_cancels_the_note_once_and_returns_to_pending()
    {
        var s = await ConfirmedAsync();
        var firstReference = await CreateReferenceAsync(s);

        await s.ReverseAsync();

        Assert.Equal([DocEntry], s.Sap.CancelledPurchaseInvoices);
        await AssertBackToPendingWithoutSapFieldsAsync(s);
        var saved = await s.LoadAsync();
        Assert.Null(saved.ApprovedBy);
        // O pedido encerra o ciclo da sonda: mesma referência do esboço que gerou a nota.
        var cancel = await CancelRequestAsync(s);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DocEntry, firstReference),
            (cancel.Status, cancel.SapDocEntry, cancel.Reference));
        Assert.Equal(SapRequestDocumentType.PurchaseInvoice, cancel.DocumentType);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        // Transação própria (a do Confirmar mais a do Estornar) e a trava solta.
        Assert.Equal((2, 2, 0), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
        Assert.Equal(0, s.Lock.LocksHeld);

        // Confirmar de novo: outro esboço (referência nova) e outra nota; a cancelada nunca é adotada nem é duplicidade.
        s.ProgramNextPosting(SecondDraftEntry, SecondDocEntry, SecondDocNum);
        s.Db.Context.ChangeTracker.Clear();
        await s.ConfirmAsync();

        var again = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, again.InvoiceStatus);
        Assert.Equal(((int?)SecondDocEntry, (int?)SecondDraftEntry), (again.SapDocEntry, again.SapDraftEntry));
        Assert.Null(again.SapPendingReason);
        Assert.Equal([DraftEntry, SecondDraftEntry], s.Sap.ConvertedDrafts);
        Assert.Equal(2, s.Sap.CreateAttempts);
        var creates = (await s.RequestsAsync()).Where(r => r.Operation == SapRequestOperation.CreateDraft).ToList();
        Assert.Equal(2, creates.Count);
        Assert.NotEqual(creates[0].Reference, creates[1].Reference);
        Assert.Single(s.Sap.CancelledPurchaseInvoices);
    }

    [Fact]
    public async Task Reverse_edit_and_confirm_posts_the_edited_note()
    {
        var s = await ConfirmedAsync();
        await s.ReverseAsync();

        s.Db.Context.ChangeTracker.Clear();
        await s.UpdateAsync(d =>
        {
            d.TaxDocumentNumber = "992116";
            d.ChaveNFe = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, "992116");
        });
        s.ProgramNextPosting(SecondDraftEntry, SecondDocEntry, SecondDocNum, number: 992116);
        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)SecondDocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(992116, s.Sap.CreatedPurchaseInvoiceDrafts.Last().SequenceSerial);
        Assert.Equal([DraftEntry, SecondDraftEntry], s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Reverse_reported_by_the_sync_never_calls_sap()
    {
        var s = await ConfirmedAsync();

        await s.ReverseAsync(sapAlreadyCancelled: true);

        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        await AssertBackToPendingWithoutSapFieldsAsync(s);
    }

    // ---------- Review Focus 5: recusa do SAP depois das regras do Siagro ----------

    [Theory]
    [InlineData("Não é possível cancelar: o título já foi pago (vínculo com pagamento efetuado).")]
    [InlineData("Período contábil fechado para a data do documento.")]
    public async Task Sap_refusal_keeps_the_document_confirmed_with_nothing_undone(string sapMessage)
    {
        var s = await ConfirmedAsync();
        await SeedOtherPurchaseTitleAsync(s);
        s.Sap.FailCancelPurchaseInvoiceWith = new DefaultException(sapMessage);
        var accounting = new QueueingAccounting(s.Db.Context);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync(accounting: accounting));

        Assert.Equal(sapMessage, e.Message);
        // A contabilização foi enfileirada ANTES do SAP (ordem de hoje) e nunca chegou ao banco.
        Assert.Equal(2, accounting.Reversals);
        await AssertStillConfirmedAsync(s);
        s.Db.Context.ChangeTracker.Clear();
        Assert.All(await s.Db.Context.FinancialDocuments.AsNoTracking().Where(d => d.OriginKey == s.Key).ToListAsync(),
            d => Assert.Equal(FinancialDocumentStatus.Open, d.Status));
        Assert.False(await s.Db.Context.JournalEntries.AnyAsync());
        Assert.Equal(sapMessage, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(SapRequestStatus.Failed, (await CancelRequestAsync(s)).Status);
        Assert.Equal((2, 1, 1), (s.Counting.Begins, s.Counting.Commits, s.Counting.Rollbacks));
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    [Fact]
    public async Task Siagro_rule_refusal_never_calls_sap_closed_fiscal_stock_month()
    {
        var s = await ConfirmedAsync();
        await s.UpdateAsync(d => d.Items.Single().MovesFiscalInventory = true);
        s.Db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 11, Status = FiscalStockPeriodStatus.Closed });
        await s.Db.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());

        Assert.Contains("está fechado", e.Message);
        await AssertNoSapCancelAsync(s);
    }

    [Fact]
    public async Task Siagro_rule_refusal_never_calls_sap_valid_counter_note()
    {
        var s = await ConfirmedAsync();
        await SeedCounterNoteAsync(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());

        Assert.Contains("contra-nota", e.Message);
        await AssertNoSapCancelAsync(s);
    }

    [Fact]
    public async Task Settled_other_purchase_title_refuses_before_sap()
    {
        var s = await ConfirmedAsync();
        await SeedOtherPurchaseTitleAsync(s, settled: 100m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());

        Assert.Contains("já tem baixa", e.Message);
        await AssertNoSapCancelAsync(s);
    }

    [Fact]
    public async Task Write_block_refuses_with_its_reason_and_nothing_changes()
    {
        var s = await ConfirmedAsync();
        s.Options = new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_X", "manager", "senha", false, "SBO_PROD");
        var reason = s.Options.WriteBlockReason;
        Assert.NotNull(reason);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());

        Assert.Equal(reason, e.Message);
        await AssertNoSapCancelAsync(s);
    }

    [Fact]
    public async Task Busy_document_is_refused_before_reading()
    {
        var s = await ConfirmedAsync();
        s.Lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, e.Message);
        await AssertNoSapCancelAsync(s);
    }

    // ---------- SAP sem resposta ----------

    [Fact]
    public async Task Unknown_cancel_result_with_note_cancelled_in_sap_proceeds()
    {
        var s = await ConfirmedAsync();
        s.Sap.CancelPurchaseInvoiceThenFailWith = Timeout();

        await s.ReverseAsync();

        await AssertBackToPendingWithoutSapFieldsAsync(s);
        Assert.Equal(SapRequestStatus.Succeeded, (await CancelRequestAsync(s)).Status);
        Assert.Null(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task Unknown_cancel_result_with_note_still_alive_refuses_and_stays_confirmed()
    {
        var s = await ConfirmedAsync();
        s.Sap.FailCancelPurchaseInvoiceWith = Timeout();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync());

        Assert.Equal(SapPurchaseInvoicePostService.CancelUnconfirmedMessage, e.Message);
        await AssertStillConfirmedAsync(s);
        var cancel = await CancelRequestAsync(s);
        Assert.Equal((SapRequestStatus.Unknown, (int?)DocEntry), (cancel.Status, cancel.SapDocEntry));
        // BR-C1b: a faixa mostra só a mensagem de negócio, nunca o texto técnico da exceção.
        Assert.Equal(SapPurchaseInvoicePostService.CancelUnconfirmedMessage, cancel.LastError);
        // O ciclo segue aberto: o cancelamento incerto não encerra a nota para a sonda.
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
        Assert.Equal(1, s.Counting.Rollbacks);
    }

    [Fact]
    public async Task Unknown_cancel_result_with_unreadable_note_refuses_and_stays_confirmed()
    {
        var s = await ConfirmedAsync();
        s.Sap.FailCancelPurchaseInvoiceWith = Timeout();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.ReverseAsync(erp: s.Service(new FailingNoteReader(s.SapDb))));

        Assert.Equal(SapPurchaseInvoicePostService.CancelUnconfirmedMessage, e.Message);
        await AssertStillConfirmedAsync(s);
        Assert.Equal(SapRequestStatus.Unknown, (await CancelRequestAsync(s)).Status);
    }

    // ---------- SAP cancelou, Siagro não gravou ----------

    [Fact]
    public async Task Save_failure_after_the_sap_cancel_leaves_a_visible_trace_and_the_next_reverse_converges()
    {
        var s = await ConfirmedAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync(db: new FailingSaveUnitOfWork(s.Db)));

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.CancelNotSavedMessage, DocNum), e.Message);
        Assert.Equal([DocEntry], s.Sap.CancelledPurchaseInvoices);
        // Continua Confirmado apontando a nota cancelada, mas com o motivo visível no documento e o rastro no registro.
        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)DocEntry), (saved.InvoiceStatus, saved.SapDocEntry));
        Assert.Equal(string.Format(SapPurchaseInvoicePostService.CancelNotSavedMessage, DocNum), saved.SapPendingReason);
        Assert.NotNull(saved.SapPendingAt);
        var cancel = await CancelRequestAsync(s);
        Assert.Equal(SapRequestStatus.Succeeded, cancel.Status);
        // BR-C1b: só a mensagem de negócio no pedido; o detalhe técnico vai para o log.
        Assert.Equal(string.Format(SapPurchaseInvoicePostService.CancelNotSavedMessage, DocNum), cancel.LastError);

        // A próxima tentativa converge pelo ramo -5002: o SAP responde 400 "já cancelada" e o cliente aceita depois de reler
        // Cancelled = tYES. Nunca pelo ramo "sem resposta" (que diria "o SAP não confirmou").
        s.Db.Context.ChangeTracker.Clear();
        await s.ReverseAsync();

        await AssertBackToPendingWithoutSapFieldsAsync(s);
        Assert.Equal([DocEntry], s.Sap.CancelledPurchaseInvoices);
        Assert.Equal(1, s.Sap.PurchaseInvoiceCancelsAlreadyClosed);
        var cancels = (await s.RequestsAsync()).Where(r => r.Operation == SapRequestOperation.CancelInvoice).ToList();
        Assert.Equal(2, cancels.Count);
        Assert.Equal((SapRequestStatus.Succeeded, (string?)null), (cancels[1].Status, cancels[1].LastError));
        Assert.DoesNotContain(cancels, r => r.LastError?.Contains(SapPurchaseInvoicePostService.CancelUnconfirmedMessage) == true);
        // Uma linha de estorno só em OPCH: o gancho do falso é idempotente.
        Assert.Equal(1, await s.SapDb.SapPurchaseInvoices.AsNoTracking().CountAsync(n => n.Canceled == "C"));
    }

    /// <summary>
    /// G5: o commit respondeu erro mas o banco gravou (resultado ambíguo). O documento está Pendente sem a nota: o aviso
    /// "não conseguiu gravar" nunca é escrito nele.
    /// </summary>
    [Fact]
    public async Task Ambiguous_commit_after_the_sap_cancel_never_leaves_the_warning_on_the_reversed_document()
    {
        var s = await ConfirmedAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ReverseAsync(db: new AmbiguousCommitUnitOfWork(s.Db)));

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.CancelNotSavedMessage, DocNum), e.Message);
        await AssertBackToPendingWithoutSapFieldsAsync(s);
    }

    /// <summary>G3: dois ciclos seguidos — cada CancelInvoice fecha o ciclo certo; 3 notas, 2 canceladas, nenhuma adotada.</summary>
    [Fact]
    public async Task Two_reverse_cycles_in_a_row_close_each_cycle_and_never_adopt()
    {
        var s = await ConfirmedAsync();
        await s.ReverseAsync();
        s.ProgramNextPosting(SecondDraftEntry, SecondDocEntry, SecondDocNum);
        s.Db.Context.ChangeTracker.Clear();
        await s.ConfirmAsync();
        s.Db.Context.ChangeTracker.Clear();
        await s.ReverseAsync();
        s.ProgramNextPosting(ThirdDraftEntry, ThirdDocEntry, ThirdDocNum);
        s.Db.Context.ChangeTracker.Clear();
        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal((InvoiceStatus.Confirmed, (int?)ThirdDocEntry, (int?)ThirdDraftEntry),
            (saved.InvoiceStatus, saved.SapDocEntry, saved.SapDraftEntry));
        Assert.Equal([DraftEntry, SecondDraftEntry, ThirdDraftEntry], s.Sap.ConvertedDrafts);
        Assert.Equal(3, s.Sap.CreateAttempts);
        Assert.Equal([DocEntry, SecondDocEntry], s.Sap.CancelledPurchaseInvoices);
        Assert.Equal(0, s.Sap.PurchaseInvoiceCancelsAlreadyClosed);

        var requests = await s.RequestsAsync();
        var creates = requests.Where(r => r.Operation == SapRequestOperation.CreateDraft).ToList();
        var cancels = requests.Where(r => r.Operation == SapRequestOperation.CancelInvoice).ToList();
        Assert.Equal(3, creates.Select(r => r.Reference).Distinct().Count());
        Assert.Equal([creates[0].Reference, creates[1].Reference], cancels.Select(r => r.Reference));
        Assert.Equal([(int?)DocEntry, SecondDocEntry], cancels.Select(r => r.SapDocEntry));
        Assert.All(cancels, r => Assert.Equal(SapRequestStatus.Succeeded, r.Status));
        // Cada efetivação foi a do seu ciclo, com a sua nota (nada adotado de um ciclo velho).
        var conversions = requests.Where(r => r.Operation == SapRequestOperation.ConvertDraft).ToList();
        Assert.Equal(creates.Select(r => r.Reference), conversions.Select(r => r.Reference));
        Assert.Equal([(int?)DocEntry, SecondDocEntry, ThirdDocEntry], conversions.Select(r => r.SapDocEntry));
        Assert.Equal(creates[2].Key, (await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice))?.Key);
        Assert.Equal(1, await s.SapDb.SapPurchaseInvoices.AsNoTracking().CountAsync(n => n.Canceled == "N"));
    }

    // ---------- nota adotada do fiscal (GAC-1226 A2): o Siagro nunca cancela no SAP a nota que não lançou ----------

    private const int InboxRowId = 88;

    /// <summary>Documento confirmado por adoção: a nota 139120 está viva no SAP e o Siagro nunca pediu nada para ela.</summary>
    internal static async Task<PurchaseInvoiceSapScenario> AdoptedAsync()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        s.AddNote(DocEntry, DocNum);
        s.AddLine(DocEntry, 0, "TRIGO", 1500m);
        await s.SapDb.SaveChangesAsync();
        // O InMemory não gera o RowId, que é o que a caixa guarda do documento.
        await s.UpdateAsync(d =>
        {
            d.RowId = InboxRowId;
            var line = d.Items.Single();
            (line.SapTaxCode, line.Cfop, line.CstIcms, line.IcmsBase, line.IcmsRate, line.IcmsValue) =
                ("1102-F01", "1102", "00", 1500m, 12m, 180m);
        });
        await TaxTestServices.PurchaseConfirm(s.Db, "SAPB1", PurchaseNfeTestSeed.Partners(), erpDocument: s.Service())
            .ConfirmAdoptedAsync(s.Key, DocEntry, DocNum, "ana");
        Assert.True((await s.LoadAsync()).SapAdopted);
        return s;
    }

    /// <summary>Nenhuma chamada à Service Layer e nenhum pedido registrado; a nota do fiscal segue viva.</summary>
    internal static async Task AssertSapUntouchedAsync(PurchaseInvoiceSapScenario s)
    {
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Equal((0, 0, 0, 0), (s.Sap.CreateAttempts, s.Sap.DeletedDrafts.Count, s.Sap.PurchaseInvoiceLookups, s.Sap.DraftStateLookups));
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal("N", (await s.SapDb.SapPurchaseInvoices.AsNoTracking().SingleAsync(n => n.DocEntry == DocEntry)).Canceled);
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    private static async Task SeedInboxRowAsync(PurchaseInvoiceSapScenario s, ReceivedDfeCoverageSituation situation)
    {
        s.Db.Context.ReceivedDfes.Add(new ReceivedDfe
        {
            BranchCode = "01", AccessKey = SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, Number),
            Source = ReceivedDfeSource.SapAddon, PurchaseInvoiceDocEntry = InboxRowId, CoverageSituation = situation,
            CreatedAt = DateTimeOffset.Now,
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    private static async Task<(int?, ReceivedDfeCoverageSituation)> InboxRowAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        var row = await s.Db.Context.ReceivedDfes.AsNoTracking().SingleAsync();
        return (row.PurchaseInvoiceDocEntry, row.CoverageSituation);
    }

    /// <summary>Cobertura de compra ligada e um vínculo vivo cobrindo a linha inteira.</summary>
    private static async Task SeedLiveLinkAsync(PurchaseInvoiceSapScenario s)
    {
        var context = s.Db.Context;
        var settings = await context.SapIntegrationSettings.FirstOrDefaultAsync(x => x.Key == 1);
        if (settings is null)
            context.SapIntegrationSettings.Add(settings = new SapIntegrationSettings { Key = 1 });
        settings.FiscalCoverageEnabled = true;
        settings.PurchaseCoverageEnabled = true;
        settings.PurchaseCoverageStartDate = new DateTime(2026, 11, 1);
        context.FiscalCoverageLinks.Add(new FiscalCoverageLink
        {
            Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseContractKey = Guid.NewGuid(),
            PurchaseInvoiceItemKey = await context.PurchaseInvoicesItems.Where(l => l.PurchaseInvoiceKey == s.Key)
                .Select(l => l.Key).SingleAsync(),
            Quantity = 1000m, Amount = 1500m, Status = FiscalCoverageStatus.Active, CreatedAt = DateTime.Now, CreatedBy = "teste",
        });
        await s.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();
    }

    /// <summary>Unidade de trabalho com o interceptor da cobertura, como em produção.</summary>
    private static UnitOfWork WithInterceptor(PurchaseInvoiceSapScenario s) =>
        TestDb.CreateUnitOfWork(s.DatabaseName, new PurchaseFiscalReconciliationCleanupInterceptor(isStandalone: false));

    [Fact]
    public async Task Reverse_of_adopted_does_not_cancel_in_sap_and_clears_sap_fields()
    {
        var s = await AdoptedAsync();
        await SeedOtherPurchaseTitleAsync(s);
        // Nem a guarda de escrita importa: nada é gravado no SAP.
        s.Options = new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_X", "manager", "senha", false, "SBO_PROD");
        var accounting = new QueueingAccounting(s.Db.Context);

        await s.ReverseAsync(accounting: accounting);

        await AssertSapUntouchedAsync(s);
        await AssertBackToPendingWithoutSapFieldsAsync(s);
        var saved = await s.LoadAsync();
        Assert.Equal((false, (string?)null, "tester"), (saved.SapAdopted, saved.ApprovedBy, saved.UpdatedBy));
        // Os efeitos do Siagro são os de sempre.
        Assert.Equal(2, accounting.Reversals);
        Assert.Equal(FinancialDocumentStatus.Canceled,
            (await s.Db.Context.FinancialDocuments.AsNoTracking().SingleAsync(d => d.OriginKey == s.Key)).Status);
    }

    [Fact]
    public async Task Reverse_of_adopted_reverses_purchase_links()
    {
        var s = await AdoptedAsync();
        await SeedLiveLinkAsync(s);
        await SeedInboxRowAsync(s, ReceivedDfeCoverageSituation.Complete);

        await s.ReverseAsync(db: WithInterceptor(s));

        s.Db.Context.ChangeTracker.Clear();
        var link = await s.Db.Context.FiscalCoverageLinks.AsNoTracking().SingleAsync();
        Assert.Equal((FiscalCoverageStatus.Reversed, "Confirmação estornada", "tester"),
            (link.Status, link.ReversalReason, link.ReversedBy));
        await AssertSapUntouchedAsync(s);
        // Continua ligada ao documento Pendente, sem dizer que está coberta.
        Assert.Equal(((int?)InboxRowId, ReceivedDfeCoverageSituation.None), await InboxRowAsync(s));
    }

    [Fact]
    public async Task Failure_recomputing_the_inbox_row_does_not_fail_the_reverse()
    {
        var s = await AdoptedAsync();
        await SeedInboxRowAsync(s, ReceivedDfeCoverageSituation.Partial);

        await s.ReverseAsync(db: new FailingSecondSaveUnitOfWork(s.Db));

        await AssertBackToPendingWithoutSapFieldsAsync(s);
        Assert.Equal(((int?)InboxRowId, ReceivedDfeCoverageSituation.Partial), await InboxRowAsync(s));
    }

    [Fact]
    public async Task Pending_after_reverse_can_be_deleted_and_frees_the_inbox_row()
    {
        var s = await AdoptedAsync();
        await s.ReverseAsync();
        // Situação velha de propósito: a exclusão a limpa sozinha.
        await SeedInboxRowAsync(s, ReceivedDfeCoverageSituation.Partial);

        await s.DeleteAsync();

        Assert.False(await s.Db.Context.PurchaseInvoices.AsNoTracking().AnyAsync(i => i.Key == s.Key));
        Assert.Equal(((int?)null, ReceivedDfeCoverageSituation.None), await InboxRowAsync(s));
        await AssertSapUntouchedAsync(s);
    }

    /// <summary>Vínculo estornado não deixa excluir o documento (FK Restrict): cancelar o Pendente devolve a NF-e à caixa.</summary>
    [Fact]
    public async Task Pending_after_reverse_with_reversed_links_frees_the_inbox_row_by_cancelling()
    {
        var s = await AdoptedAsync();
        await SeedLiveLinkAsync(s);
        await SeedInboxRowAsync(s, ReceivedDfeCoverageSituation.Complete);
        await s.ReverseAsync(db: WithInterceptor(s));
        s.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());
        Assert.Equal(PurchaseCoverageDeleteGuard.DocumentMessage, e.Message);

        await s.CancelAsync(db: WithInterceptor(s));

        Assert.Equal(InvoiceStatus.Cancelled, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal(((int?)null, ReceivedDfeCoverageSituation.None), await InboxRowAsync(s));
        await AssertSapUntouchedAsync(s);
    }

    [Fact]
    public async Task Confirming_again_after_reverse_refuses_as_duplicate()
    {
        var s = await AdoptedAsync();
        await s.ReverseAsync();
        s.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.DuplicateMessage, Number, Series, DocNum), e.Message);
        await s.AssertNothingPostedInSiagroAsync();
        await AssertSapUntouchedAsync(s);
    }

    /// <summary>
    /// O fiscal digitou outra série no SAP: a adoção reconhece a nota pela chave, e o Confirmar depois do estorno também
    /// tem de reconhecer, senão lançaria a segunda.
    /// </summary>
    [Fact]
    public async Task Confirming_again_after_reverse_finds_the_adopted_note_by_access_key()
    {
        var s = await AdoptedAsync();
        var note = s.SapDb.SapPurchaseInvoices.Single(n => n.DocEntry == DocEntry);
        (note.SeriesStr, note.AccessKey) = ("8", SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, Number));
        await s.SapDb.SaveChangesAsync();
        await s.ReverseAsync();
        s.Db.Context.ChangeTracker.Clear();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.DuplicateMessage, Number, Series, DocNum), e.Message);
        await s.AssertNothingPostedInSiagroAsync();
        await AssertSapUntouchedAsync(s);
    }

    /// <summary>A última porta antes da Service Layer: nem quem chama direto cancela a nota do fiscal.</summary>
    [Fact]
    public async Task Erp_cancellation_never_sends_an_adopted_document()
    {
        var s = await AdoptedAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(async () =>
            await s.Service().CancelAsync(await s.LoadAsync(), "tester"));

        Assert.Equal("Esta nota foi lançada no SAP pelo fiscal. Cancele-a no SAP; o Siagro acompanha.", e.Message);
        await AssertSapUntouchedAsync(s);
        await AssertStillConfirmedAsync(s);
    }

    // ---------- fora do alcance ----------

    [Fact]
    public async Task Reverse_of_a_document_confirmed_before_tracking_never_calls_sap()
    {
        var s = await CreateAsync();
        // Confirmado antes de a filial ser ligada: sem nota no SAP, mesmo com SAPB1 e a filial ligada agora.
        await s.UpdateAsync(d =>
        {
            d.InvoiceStatus = InvoiceStatus.Confirmed;
            d.ApprovedBy = "ana";
            d.Items.Single().Cfop = "1102";
        });

        await s.ReverseAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Pending, saved.InvoiceStatus);
        // Nada do SAP muda no documento não acompanhado (nem o imposto da linha, que não veio do SAP).
        Assert.Equal("1102", saved.Items.Single().Cfop);
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal((0, 0), (s.Counting.Begins, s.Counting.Commits));
        // A trava é tomada (SAPB1) e solta.
        Assert.Equal((1, 0), (s.Lock.LockAttempts, s.Lock.LocksHeld));
    }

    [Fact]
    public async Task Standalone_port_reverses_as_today()
    {
        var s = await CreateAsync();
        await s.UpdateAsync(d => d.InvoiceStatus = InvoiceStatus.Confirmed);

        await s.ReverseAsync(erp: new NullPurchaseInvoiceErpDocument());

        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
        Assert.Equal((0, 0), (s.Counting.Begins, s.Lock.LockAttempts));
    }

    // ---------- apoio ----------

    internal static async Task AssertNoSapCancelAsync(PurchaseInvoiceSapScenario s)
    {
        Assert.Empty(s.Sap.CancelledPurchaseInvoices);
        Assert.DoesNotContain(await s.RequestsAsync(), r => r.Operation == SapRequestOperation.CancelInvoice);
        await AssertStillConfirmedAsync(s);
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    /// <summary>Título da "outra compra" do documento (em SAPB1 a confirmação não os cria: semeado à mão).</summary>
    internal static async Task SeedOtherPurchaseTitleAsync(PurchaseInvoiceSapScenario s, decimal settled = 0m)
    {
        s.Db.Context.FinancialDocuments.Add(new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FD-OUTRA-1", CardCode = PurchaseNfeTestSeed.Supplier, BranchCode = "01",
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Firm,
            OriginType = FinancialDocumentOrigin.OtherPurchaseInvoice, OriginKey = s.Key, Status = FinancialDocumentStatus.Open,
            DocumentDate = new DateTime(2026, 11, 30), DueDate = new DateTime(2026, 12, 30), NetAmount = 1500m,
            SettledAmount = settled,
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>Contra-nota válida emitida a partir do documento.</summary>
    internal static async Task SeedCounterNoteAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.PurchaseInvoices.Add(new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000124", IssuerType = DocumentIssuerType.Own, InvoiceType = PurchaseInvoiceType.Normal,
            TaxDocumentKind = TaxDocumentKind.Nfe, InvoiceStatus = InvoiceStatus.Confirmed, NfeStatus = NfeStatus.Authorized,
            ProducerInvoiceKey = s.Key, IssueDate = new DateTime(2026, 11, 30),
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>Contabilização que só enfileira um lançamento no contexto (quem grava é o chamador), contando os estornos.</summary>
    internal sealed class QueueingAccounting(AppDbContext context) : IAccountingPostingService
    {
        public int Reversals { get; private set; }

        public Task<JournalEntry?> PostAsync(string code, PostingContext context, string user, CancellationToken ct = default) =>
            Task.FromResult<JournalEntry?>(null);

        public Task<JournalEntry?> PostReversalAsync(string code, PostingContext postingContext, string originalEvent,
            string user, CancellationToken ct = default)
        {
            Reversals++;
            var entry = new JournalEntry
            {
                PostingDate = DateTime.Today, BranchCode = "01", Batch = "008810", DocumentNumber = $"E{Reversals}",
                StandardPostingCode = code, CreatedBy = user,
            };
            context.JournalEntries.Add(entry);
            return Task.FromResult<JournalEntry?>(entry);
        }
    }

    /// <summary>Unidade de trabalho cujo SaveChanges "cai" (a transação é a de verdade).</summary>
    internal sealed class FailingSaveUnitOfWork(UnitOfWork inner) : IUnitOfWork
    {
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();
        public Task SaveChangesAsync() => throw new InvalidOperationException("queda no SaveChanges");
    }

    /// <summary>A gravação do estorno passa; a seguinte (a situação da caixa) cai.</summary>
    private sealed class FailingSecondSaveUnitOfWork(UnitOfWork inner) : IUnitOfWork
    {
        private int _saves;

        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => inner.CommitAsync();
        public Task RollbackAsync() => inner.RollbackAsync();
        public Task SaveChangesAsync() =>
            ++_saves == 1 ? inner.SaveChangesAsync() : throw new InvalidOperationException("queda no segundo SaveChanges");
    }

    /// <summary>Commit ambíguo: o banco gravou (o InMemory grava no SaveChanges) e o cliente recebeu erro.</summary>
    internal sealed class AmbiguousCommitUnitOfWork(UnitOfWork inner) : IUnitOfWork
    {
        public AppDbContext Context => inner.Context;
        public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
        public Task CommitAsync() => throw new InvalidOperationException("conexão caiu na resposta do commit");
        public Task RollbackAsync() => inner.RollbackAsync();
        public Task SaveChangesAsync() => inner.SaveChangesAsync();
    }

    /// <summary>Leitor do banco do SAP que não consegue ler a nota pelo DocEntry.</summary>
    internal sealed class FailingNoteReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default) =>
            throw new TimeoutException("banco do SAP lento");
    }
}
