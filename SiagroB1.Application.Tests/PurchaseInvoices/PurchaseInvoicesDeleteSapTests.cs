using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Sap;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.PurchaseInvoices;

/// <summary>
/// Excluir o Documento de Entrada Pendente em SAPB1 (GAC-1226 fatia 3, Task 8, spec §6.4): o esboço aberto que uma tentativa
/// de confirmar deixou no SAP é apagado (exclusão guardada: nunca apaga uma nota); nota viva de uma tentativa anterior
/// recusa e o documento continua (anti-objetivo: excluir o documento com a nota lançada no SAP).
/// </summary>
public class PurchaseInvoicesDeleteSapTests
{
    private const string Reference = "A1B2C3D4E5F6";

    private static readonly TimeSpan Settled = SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1);

    private static async Task<PurchaseInvoiceSapScenario> ScenarioAsync()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        return s;
    }

    /// <summary>Tentativa anterior: o esboço <see cref="DraftEntry"/> criado (pedido Succeeded) e ainda aberto no SAP.</summary>
    private static async Task SeedLeftoverDraftAsync(PurchaseInvoiceSapScenario s)
    {
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, Reference, "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Succeeded, draftEntry: DraftEntry);
        s.Sap.SeedOpenPurchaseInvoiceDraft(DraftEntry);
    }

    private static async Task<bool> ExistsAsync(PurchaseInvoiceSapScenario s)
    {
        s.Db.Context.ChangeTracker.Clear();
        return await s.Db.Context.PurchaseInvoices.AnyAsync(i => i.Key == s.Key);
    }

    [Fact]
    public async Task Leftover_open_draft_is_deleted_and_the_document_is_deleted()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);

        await s.DeleteAsync();

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.False(await ExistsAsync(s));
        var delete = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft);
        Assert.Equal((SapRequestStatus.Succeeded, Reference, (int?)DraftEntry), (delete.Status, delete.Reference, delete.SapDraftEntry));
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(0, s.Lock.LocksHeld);
    }

    [Fact]
    public async Task Live_note_of_a_previous_attempt_refuses_and_the_document_stays()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
        await s.SapDb.SaveChangesAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.Equal(SapPurchaseInvoicePostService.LiveNoteOnDeleteMessage, e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Draft_that_became_a_note_during_the_delete_refuses_and_the_document_stays()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        s.Sap.AfterDelete = () =>
        {
            s.AddNote(DocEntry, DocNum, draftKey: DraftEntry);
            s.SapDb.SaveChanges();
        };

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.Equal(SapPurchaseInvoicePostService.LiveNoteOnDeleteMessage, e.Message);
        Assert.True(await ExistsAsync(s));
        // O rastro: o pedido de exclusão incerto (o ciclo segue aberto) e a efetivação Unknown com a nota.
        var requests = await s.RequestsAsync();
        Assert.Equal(SapRequestStatus.Unknown, requests.Single(r => r.Operation == SapRequestOperation.DeleteDraft).Status);
        Assert.Equal((int?)DocEntry, requests.Single(r => r.Operation == SapRequestOperation.ConvertDraft).SapDocEntry);
        Assert.NotNull(await s.Log.LastOpenCreateAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));
    }

    [Fact]
    public async Task Sap_refusing_the_draft_delete_refuses_and_the_document_stays()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        s.Sap.FailDeleteEntries.Add(DraftEntry);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.StartsWith("O esboço da nota de entrada deixado no SAP", e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Equal(SapRequestStatus.Failed,
            (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft).Status);
    }

    [Fact]
    public async Task Uncertain_conversion_within_the_settle_time_refuses_then_after_it_deletes()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        var convert = await s.Log.OpenAsync(s.Key, SapRequestOperation.ConvertDraft, Reference, "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(convert, SapRequestStatus.Unknown, draftEntry: DraftEntry);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        // P1: texto neutro (antes: UnconfirmedMessage, que mandava "confirmar de novo").
        Assert.Equal(SapPurchaseInvoicePostService.LeftoverUnconfirmedMessage, e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Empty(s.Sap.DeletedDrafts);

        s.Clock.Advance(Settled);
        await s.DeleteAsync();

        Assert.Equal([DraftEntry], s.Sap.DeletedDrafts);
        Assert.False(await ExistsAsync(s));
    }

    [Fact]
    public async Task Without_an_open_cycle_nothing_is_asked_to_sap()
    {
        var s = await ScenarioAsync();

        await s.DeleteAsync();

        Assert.False(await ExistsAsync(s));
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Equal((0, 0), (s.Sap.PurchaseInvoiceLookups, s.Sap.DraftStateLookups));
        Assert.Empty(await s.RequestsAsync());
        Assert.Equal((1, 0), (s.Lock.LockAttempts, s.Lock.LocksHeld));
    }

    [Fact]
    public async Task Write_block_with_an_open_cycle_refuses_with_its_reason()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        s.Options = new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_X", "manager", "senha", false, "SBO_PROD");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.Equal(s.Options.WriteBlockReason, e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Equal(0, s.Sap.DraftStateLookups);
    }

    // ---------- rodada de acabamento (P1, P2) ----------

    /// <summary>P1: o SAP RECUSA o DELETE do esboço que sobrou → o motivo dele e "apague no SAP e exclua de novo".</summary>
    [Fact]
    public async Task P1_sap_refusing_the_leftover_draft_delete_says_why_and_to_delete_again()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        s.Sap.FailDeleteWith = new DefaultException("O SAP recusou: Documento bloqueado por outro usuário.");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.Equal(string.Format(SapPurchaseInvoicePostService.LeftoverDraftDeleteRefusedMessage, DraftEntry,
            "O SAP recusou: Documento bloqueado por outro usuário", "exclua"), e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Equal(SapRequestStatus.Failed,
            (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.DeleteDraft).Status);
    }

    /// <summary>P1: criação do esboço sem resposta e recente (nada achado ainda) → texto neutro, nada apagado.</summary>
    [Fact]
    public async Task P1_recent_uncertain_create_says_wait_and_try_again()
    {
        var s = await ScenarioAsync();
        var create = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, Reference, "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(create, SapRequestStatus.Unknown);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.Equal(SapPurchaseInvoicePostService.LeftoverUnconfirmedMessage, e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    /// <summary>P2: a leitura do SAP falha na sonda do Excluir → a recusa de leitura (nunca exclui às cegas).</summary>
    [Fact]
    public async Task P2_previous_attempt_that_cannot_be_read_refuses_with_the_read_message()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);
        s.Sap.FailDraftStateWith = new TimeoutException("Service Layer lenta");

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.DeleteAsync());

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.True(await ExistsAsync(s));
        Assert.Empty(s.Sap.DeletedDrafts);
    }

    [Fact]
    public async Task Standalone_port_deletes_as_today()
    {
        var s = await ScenarioAsync();
        await SeedLeftoverDraftAsync(s);

        await s.DeleteAsync(new NullPurchaseInvoiceErpDocument());

        Assert.False(await ExistsAsync(s));
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Equal(0, s.Lock.LockAttempts);
    }
}
