using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// A porta SAP do Documento de Entrada fora do Confirmar (GAC-1226 fatia 3): a trava do documento, a decisão de lançar e
/// o fechamento do pedido de efetivação depois da gravação do Siagro. O fluxo completo está em
/// <c>PurchaseInvoicesConfirmSapTests</c>.
/// </summary>
public class SapPurchaseInvoicePostServiceTests
{
    [Fact]
    public async Task Lock_taken_by_another_request_is_refused_with_the_busy_message()
    {
        var s = await CreateAsync();
        s.Lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.Service().LockAsync(s.Key));

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, e.Message);
    }

    [Fact]
    public async Task Busy_lock_refuses_the_confirmation_before_reading_the_document()
    {
        var s = await CreateAsync();
        s.Lock.EmissionBusy = true;

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(SapPurchaseInvoicePostService.BusyMessage, e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    [Fact]
    public async Task Lock_is_the_document_emission_lock_and_is_released()
    {
        var s = await CreateAsync();

        await using (await s.Service().LockAsync(s.Key))
            Assert.Equal(1, s.Lock.LocksHeld);

        Assert.Equal((1, 0), (s.Lock.LockAttempts, s.Lock.LocksHeld));
    }

    [Fact]
    public async Task Tracked_document_on_an_enabled_branch_posts_on_confirm()
    {
        var s = await CreateAsync();

        Assert.True(await s.Service().PostsOnConfirmAsync(await s.LoadAsync()));
    }

    [Fact]
    public async Task Standalone_never_posts()
    {
        var s = await CreateAsync();
        s.Erp = "STANDALONE";

        Assert.False(await s.Service().PostsOnConfirmAsync(await s.LoadAsync()));
    }

    [Fact]
    public async Task After_save_the_conversion_request_is_closed_succeeded_with_draft_and_note()
    {
        var s = await CreateAsync();

        await s.ConfirmAsync();

        var conversion = (await s.RequestsAsync()).Single(r => r.Operation == SapRequestOperation.ConvertDraft);
        Assert.Equal((SapRequestStatus.Succeeded, (int?)DraftEntry, (int?)DocEntry),
            (conversion.Status, conversion.SapDraftEntry, conversion.SapDocEntry));
    }

    [Fact]
    public async Task Post_saved_and_not_saved_without_a_posting_do_nothing()
    {
        var s = await CreateAsync();
        var service = s.Service();
        var document = await s.LoadAsync();

        await service.PostSavedAsync(document);
        await service.PostNotSavedAsync(document, new InvalidOperationException("x"));

        Assert.Empty(await s.RequestsAsync());
    }
}
