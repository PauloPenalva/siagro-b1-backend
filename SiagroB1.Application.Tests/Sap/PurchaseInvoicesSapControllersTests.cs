using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.AspNetCore.OData.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.PurchaseInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Web.Actions.Sap;
using SiagroB1.Web.Functions.PurchaseInvoices;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Atualizar situação" e último erro do SAP do Documento de Entrada (GAC-1226 fatia 3, Task 11): as respostas HTTP dos
/// dois controladores, em SAPB1 e em STANDALONE (onde os serviços do SAP não existem).
/// </summary>
public class PurchaseInvoicesSapControllersTests
{
    private const string KeyRequired = "Parâmetro obrigatório: Key.";

    private static SapPurchaseInvoiceSyncService Sync(PurchaseInvoiceSapScenario s) =>
        new(new AppDbContext(TestDb.Options(s.DatabaseName)), new SapPurchaseInvoiceReader(s.SapDb),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new FakeCompanyContext(),
            new InMemorySapInvoiceSyncLock(), s.Clock, NullLogger<SapPurchaseInvoiceSyncService>.Instance, s.Log, s.Sap,
            s.Options);

    private static string ErrorOf(IActionResult result) => Assert.IsType<BadRequestODataResult>(result).Error.Message;

    [Fact]
    public async Task Refresh_refuses_in_standalone()
    {
        var result = await new PurchaseInvoicesRefreshSapStatusController(sync: null)
            .PostAsync(new ODataActionParameters { ["Key"] = Guid.NewGuid() });

        Assert.Equal(SalesInvoicesRefreshSapStatusController.SapOnlyMessage, ErrorOf(result));
    }

    [Fact]
    public async Task Refresh_without_the_key_or_the_body_is_400()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();
        var controller = new PurchaseInvoicesRefreshSapStatusController(Sync(s));

        Assert.Equal(KeyRequired, ErrorOf(await controller.PostAsync(new ODataActionParameters())));
        Assert.Equal(KeyRequired, ErrorOf(await controller.PostAsync(null!)));
        Assert.Equal(KeyRequired, ErrorOf(await controller.PostAsync(new ODataActionParameters { ["Key"] = "não é guid" })));
    }

    [Fact]
    public async Task Refresh_of_an_unknown_document_is_404()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();

        var result = await new PurchaseInvoicesRefreshSapStatusController(Sync(s))
            .PostAsync(new ODataActionParameters { ["Key"] = Guid.NewGuid() });

        Assert.Equal("Documento de entrada não encontrado.", Assert.IsType<NotFoundODataResult>(result).Error.Message);
    }

    [Fact]
    public async Task Refresh_of_a_document_not_posted_by_siagro_is_400_with_the_message()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();

        var result = await new PurchaseInvoicesRefreshSapStatusController(Sync(s))
            .PostAsync(new ODataActionParameters { ["Key"] = s.Key });

        Assert.Equal(SapPurchaseInvoiceSyncService.NotPostedBySiagroMessage, ErrorOf(result));
    }

    /// <summary>
    /// RR9: Pendente acompanhado com aviso e sem ciclo aberto (a nota foi cancelada no SAP e a sincronização o devolveu): 200
    /// com a situação atual. A recusa "não foi lançado pelo Siagro" fica para quem nunca teve nada no SAP (teste acima).
    /// </summary>
    [Fact]
    public async Task Refresh_of_a_pending_document_with_a_warning_and_no_cycle_returns_the_status_dto()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        const string warning = "A nota de entrada foi cancelada no SAP em 29/11/2026: confira e confirme de novo, ou cancele o documento.";
        await s.UpdateAsync(d => SiagroB1.Application.Services.PurchaseInvoices.PurchaseInvoiceSapTracking.SetPending(d, warning, DateTime.Now));

        var result = await new PurchaseInvoicesRefreshSapStatusController(Sync(s))
            .PostAsync(new ODataActionParameters { ["Key"] = s.Key });

        var dto = Assert.IsType<PurchaseInvoiceSapStatusDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(("Pending", (int?)null, warning), (dto.InvoiceStatus, dto.SapDocEntry, dto.SapPendingReason));
    }

    [Fact]
    public async Task Refresh_of_a_live_note_returns_the_status_dto()
    {
        var s = await PurchaseInvoicesReverseSapTests.ConfirmedAsync();

        var result = await new PurchaseInvoicesRefreshSapStatusController(Sync(s))
            .PostAsync(new ODataActionParameters { ["Key"] = s.Key });

        var dto = Assert.IsType<PurchaseInvoiceSapStatusDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("Confirmed", dto.InvoiceStatus);
        Assert.Equal(DocEntry, dto.SapDocEntry);
        Assert.Equal(DocNum, dto.SapDocNum);
    }

    [Fact]
    public async Task Last_error_answers_empty_in_standalone()
    {
        var result = await new PurchaseInvoicesSapLastErrorController().GetAsync(Guid.NewGuid());

        Assert.Equal(string.Empty, Assert.IsType<OkObjectResult>(result).Value);
    }

    [Fact]
    public async Task Last_error_is_the_sap_message_of_the_failed_purchase_invoice_request_only()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var controller = new PurchaseInvoicesSapLastErrorController(s.Log);

        // Pedido de saída com a mesma chave: não é deste documento.
        var sales = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "SALESREF0001", "tester");
        await s.Log.CloseAsync(sales, SapRequestStatus.Failed, error: "erro da saída");
        Assert.Equal(string.Empty, Assert.IsType<OkObjectResult>(await controller.GetAsync(s.Key)).Value);

        var failed = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "PURCHREF0001", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(failed, SapRequestStatus.Failed, error: "erro do SAP na entrada");
        Assert.Equal("erro do SAP na entrada", Assert.IsType<OkObjectResult>(await controller.GetAsync(s.Key)).Value);

        var later = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "PURCHREF0002", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(later, SapRequestStatus.Succeeded);
        Assert.Equal(string.Empty, Assert.IsType<OkObjectResult>(await controller.GetAsync(s.Key)).Value);
    }


    /// <summary>
    /// GAC-1226 fatia 5: o Documento de Entrada mostra, numa faixa só, o pedido MAIS RECENTE entre a nota de entrada e a
    /// devolução de compra; o resolvido pela limpeza de órfãos não é erro.
    /// </summary>
    [Fact]
    public async Task Last_error_spans_purchase_invoice_and_purchase_return_requests_and_skips_the_resolved_cleanup()
    {
        var s = await PurchaseInvoiceSapScenario.CreateAsync();
        var controller = new PurchaseInvoicesSapLastErrorController(s.Log);

        var invoice = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "PURCHREF0001", "tester",
            SapRequestDocumentType.PurchaseInvoice);
        await s.Log.CloseAsync(invoice, SapRequestStatus.Failed, error: "erro da entrada");
        await Task.Delay(20);
        var returned = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "RETURNREF001", "tester",
            SapRequestDocumentType.PurchaseReturn);
        await s.Log.CloseAsync(returned, SapRequestStatus.Failed, error: "erro da devolução");

        Assert.Equal("erro da devolução", Assert.IsType<OkObjectResult>(await controller.GetAsync(s.Key)).Value);
        Assert.Equal("erro da devolução", await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice,
            SapRequestDocumentType.PurchaseReturn));
        // Só a nota de entrada: a devolução não aparece.
        Assert.Equal("erro da entrada", await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice));

        await Task.Delay(20);
        var cleaned = await s.Log.OpenAsync(s.Key, SapRequestOperation.CreateDraft, "RETURNREF002", "tester",
            SapRequestDocumentType.PurchaseReturn);
        await s.Log.CloseAsync(cleaned, SapRequestStatus.Failed, error: SapDraftOrphanCleaner.ResolvedPrefix + " nada a apagar.");
        Assert.Equal(string.Empty, await s.Log.LastErrorAsync(s.Key, SapRequestDocumentType.PurchaseInvoice,
            SapRequestDocumentType.PurchaseReturn));
    }
}
