using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using SiagroB1.Web.Actions.Nfe;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>"Devolver" em SAPB1 (GAC-1226 fatia 5, spec §6.1 e §6.3): origens aceitas, recusas e saldo devolvível do SAP.</summary>
public class SapPurchaseReturnCreateTests
{
    private const string Reason = "Produto fora do padrão.";

    [Fact]
    public async Task Partial_return_of_the_third_party_is_created_pending_with_the_origin_usage()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);

        var created = await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 40m), "tester");

        var saved = await scenario.LoadAsync(created.Key);
        Assert.Equal((DocumentIssuerType.Own, PurchaseInvoiceType.Return, true, InvoiceStatus.Pending, origin.Key),
            (saved.IssuerType, saved.InvoiceType, saved.IsNfeReturn, saved.InvoiceStatus, saved.PurchaseInvoiceOriginKey!.Value));
        var line = Assert.Single(saved.Items);
        Assert.Equal((PurchaseReturnSapScenario.Item, 40m, PurchaseReturnSapScenario.Usage, origin.Items.Single().Key),
            (line.ItemCode, line.Quantity, line.UsageCode!.Value, line.PurchaseInvoiceItemOriginKey));
        Assert.Null(line.NfeItemNumber);
        Assert.Null(saved.SapDocEntry);
    }

    [Fact]
    public async Task Authorized_counter_note_is_returned_in_sapb1()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await scenario.LoadAsync(scenario.CounterNoteKey);

        var created = await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 40m), "tester");

        var saved = await scenario.LoadAsync(created.Key);
        Assert.Equal((InvoiceStatus.Pending, origin.Key), (saved.InvoiceStatus, saved.PurchaseInvoiceOriginKey!.Value));
        Assert.Equal(PurchaseReturnSapScenario.Usage, saved.Items.Single().UsageCode);
    }

    [Fact]
    public async Task Producer_note_without_sap_note_is_refused_pointing_to_the_counter_note()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();

        var e = await RefusedAsync(scenario, scenario.ProducerNoteKey);

        Assert.Equal(PurchaseInvoicesNfeReturnCreateService.ProducerNoteNotInSapMessage, e.Message);
        Assert.Equal("Esta nota do produtor não está no SAP: devolva pela contra-nota.", e.Message);
    }

    [Fact]
    public async Task Cerealist_entry_without_sap_note_is_refused()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.UpdateAsync(scenario.ThirdPartyKey, d => d.SapDocEntry = null);

        var e = await RefusedAsync(scenario, scenario.ThirdPartyKey);

        Assert.Equal("Este documento não foi lançado no SAP pelo Siagro: faça a devolução direto no SAP.", e.Message);
    }

    [Fact]
    public async Task Ordinary_own_entry_is_refused_as_not_posted_by_siagro()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.UpdateAsync(scenario.CounterNoteKey, d => d.ProducerInvoiceKey = null);

        var e = await RefusedAsync(scenario, scenario.CounterNoteKey);

        Assert.Equal(PurchaseInvoicesNfeReturnCreateService.NotPostedBySiagroMessage, e.Message);
    }

    [Fact]
    public async Task Counter_note_not_authorized_is_refused()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.UpdateAsync(scenario.CounterNoteKey, d => d.NfeStatus = NfeStatus.Processing);

        var e = await RefusedAsync(scenario, scenario.CounterNoteKey);

        Assert.Equal(PurchaseInvoicesNfeReturnCreateService.CounterNoteNotAuthorizedMessage, e.Message);
    }

    [Fact]
    public async Task Branch_off_is_refused_with_the_gate_message()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var branch = await scenario.Db.Context.Branchs.SingleAsync(b => b.Code == PurchaseReturnSapScenario.Branch);
        branch.SapNfSequenceCode = null;
        await scenario.Db.SaveChangesAsync();
        scenario.Db.Context.ChangeTracker.Clear();

        var e = await RefusedAsync(scenario, scenario.ThirdPartyKey);

        Assert.Equal("A filial 03 não emite NF-e pelo Siagro.", e.Message);
    }

    [Theory]
    [InlineData(PurchaseInvoiceType.ValueComplement, "Complemento de valor não tem devolução.")]
    [InlineData(PurchaseInvoiceType.IcmsComplement, "Complemento de ICMS não tem devolução.")]
    public async Task Complements_keep_the_current_refusal(PurchaseInvoiceType type, string message)
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.UpdateAsync(scenario.ThirdPartyKey, d => d.InvoiceType = type);

        Assert.Equal(message, (await RefusedAsync(scenario, scenario.ThirdPartyKey)).Message);
    }

    [Fact]
    public async Task Custody_note_keeps_the_current_refusal()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.UpdateAsync(scenario.ThirdPartyKey, d => d.CustodyRole = StorageCustodyRole.ProcessingEntry);

        var e = await RefusedAsync(scenario, scenario.ThirdPartyKey);

        Assert.StartsWith("Nota de custódia (armazenagem) não é devolvida", e.Message);
    }

    [Fact]
    public async Task Quantity_returned_outside_siagro_in_sap_reduces_the_balance()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.AddSapReturnAsync(1500, 40m);
        await scenario.AddSapReturnAsync(1501, 30m, canceled: "Y");
        // Linha de estorno do cancelamento ('C'), como o SAP grava: não conta (revisão final, item 4c).
        await scenario.AddSapReturnAsync(1502, 30m, canceled: "C");
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 70m), "tester"));

        Assert.Equal("O item P000803 já tem 40 devolvido no SAP fora do Siagro; disponível 60.", e.Message);
        Assert.False(await scenario.Db.Context.PurchaseInvoices.AnyAsync(i => i.PurchaseInvoiceOriginKey == origin.Key));
        await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 60m), "tester");
    }

    [Fact]
    public async Task Siagro_return_already_in_sap_counts_once()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);
        var first = await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 30m), "tester");
        await scenario.UpdateAsync(first.Key, d => d.SapDocEntry = 1687);
        await scenario.AddSapReturnAsync(1687, 30m);

        var second = await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 70m), "tester");

        Assert.Equal(70m, (await scenario.LoadAsync(second.Key)).Items.Single().Quantity);
    }

    /// <summary>
    /// Revisão final, item 3: origem 100, devolução de 100 emitida no SAP (ORPC 1687), "Cancelar NF-e" concluído (a ORPC
    /// cancelada no SAP com a linha de estorno 'C' e o documento Cancelado pelo caminho pós-NF-e) → devolver 100 de novo.
    /// </summary>
    [Fact]
    public async Task Cancelling_the_return_restores_the_returnable_balance_of_the_origin()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);
        var first = await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 100m), "tester");
        await scenario.UpdateAsync(first.Key, d =>
        {
            d.SapDocEntry = 1687;
            d.SapDocNum = 1687;
            d.InvoiceStatus = InvoiceStatus.Confirmed;
            d.NfeStatus = NfeStatus.Authorized;
        });
        await scenario.AddSapReturnAsync(1687, 100m);
        await Assert.ThrowsAsync<DefaultException>(() =>
            scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 100m), "tester"));

        // O que o "Cancelar NF-e" deixa: no SAP, a ORPC cancelada e a linha de estorno; no Siagro, o documento Cancelado.
        (await scenario.SapDb.SapPurchaseCreditNotes.SingleAsync(n => n.DocEntry == 1687)).Canceled = "Y";
        await scenario.SapDb.SaveChangesAsync();
        await scenario.AddSapReturnAsync(1688, 100m, canceled: "C");
        await scenario.UpdateAsync(first.Key, d => d.NfeStatus = NfeStatus.Cancelled);
        await new PurchaseInvoicesCancelService(scenario.Db,
                FinancialDocumentTestServices.OtherPurchase(scenario.Db, null, "SAPB1", new FakeBusinessPartnerService()))
            .CancelAfterNfeAsync(first.Key, "tester");
        scenario.Db.Context.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Cancelled, (await scenario.LoadAsync(first.Key)).InvoiceStatus);

        var again = await scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 100m), "tester");

        Assert.Equal(100m, (await scenario.LoadAsync(again.Key)).Items.Single().Quantity);
    }

    /// <summary>Revisão final, item 5: em SAPB1 sem a regra do produtor rural registrada, erro de registro (como o saldo).</summary>
    [Fact]
    public async Task Missing_rural_producer_rule_in_sapb1_is_a_wiring_error()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        await scenario.UpdateAsync(scenario.ThirdPartyKey, d => d.SapDocEntry = null);
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Service(withRuralProducers: false)
            .ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 40m), "tester"));

        Assert.Equal("Regra do produtor rural do SAP não registrada.", e.Message);
    }

    [Fact]
    public async Task Sap_read_failure_is_refused_with_the_read_message()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);

        var e = await Assert.ThrowsAsync<DefaultException>(() => scenario.Service(new FailingReader(scenario.SapDb))
            .ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 40m), "tester"));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
    }

    [Fact]
    public async Task Action_without_item_numbers_is_accepted()
    {
        var scenario = await PurchaseReturnSapScenario.CreateAsync();
        var origin = await scenario.LoadAsync(scenario.ThirdPartyKey);
        var controller = new PurchaseInvoicesCreateNfeReturnController(scenario.Service())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = await controller.PostAsync(new ODataActionParameters
        {
            ["Key"] = origin.Key,
            ["OriginItemKeys"] = new List<Guid> { origin.Items.Single().Key!.Value },
            ["Quantities"] = new List<double> { 40d },
            ["Reason"] = Reason,
        });

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(40m, (await scenario.LoadAsync((Guid)ok.Value!)).Items.Single().Quantity);
    }

    // MapBaseLines (spec §6.3, Ruling C1): posição em Ordered = LineNum, conferida por item e quantidade.

    private static PurchaseInvoice Origin(params (string Item, decimal Quantity)[] lines)
    {
        var origin = new PurchaseInvoice { Key = Guid.NewGuid(), CardCode = "F", SapDocEntry = 139151, SapDocNum = 5120 };
        foreach (var (item, quantity) in lines)
            origin.AddItem(new PurchaseInvoiceItem { Key = Guid.NewGuid(), ItemCode = item, Quantity = quantity });
        return origin;
    }

    [Fact]
    public void Map_base_lines_uses_the_position_in_the_draft_order()
    {
        var origin = Origin(("C", 30m), ("A", 10m), ("B", 20m));
        var third = origin.Items.Single(i => i.ItemCode == "C");

        var map = SapPurchaseBaseLineMap.MapBaseLines(origin, [third],
            [new(0, "A", 10m, 47), new(1, "B", 20m, 47), new(2, "C", 30m, 47)]);

        Assert.Equal(2, map[third.Key!.Value]);
    }

    [Theory]
    [InlineData("X", 30)]
    [InlineData("C", 31)]
    public void Map_base_lines_refuses_another_item_or_quantity(string sapItem, int sapQuantity)
    {
        var origin = Origin(("A", 10m), ("C", 30m));

        var e = Assert.Throws<DefaultException>(() => SapPurchaseBaseLineMap.MapBaseLines(origin,
            [origin.Items.Single(i => i.ItemCode == "C")], [new(0, "A", 10m, 47), new(1, sapItem, sapQuantity, 47)]));

        Assert.Equal("A linha do item C não foi achada na nota de entrada 5120 do SAP.", e.Message);
    }

    [Fact]
    public void Map_base_lines_refuses_when_sap_has_fewer_lines()
    {
        var origin = Origin(("A", 10m), ("C", 30m));

        Assert.Throws<DefaultException>(() => SapPurchaseBaseLineMap.MapBaseLines(origin,
            [origin.Items.Single(i => i.ItemCode == "C")], [new(0, "A", 10m, 47)]));
    }

    [Fact]
    public void Map_base_lines_maps_a_repeated_item_by_position()
    {
        var origin = Origin(("A", 10m), ("A", 10m));
        var ordered = SapPurchaseInvoiceDraftBuilder.Ordered(origin.Items);

        var map = SapPurchaseBaseLineMap.MapBaseLines(origin, ordered, [new(0, "A", 10m, 47), new(1, "A", 10m, 47)]);

        Assert.Equal((0, 1), (map[ordered[0].Key!.Value], map[ordered[1].Key!.Value]));
    }

    private static async Task<DefaultException> RefusedAsync(PurchaseReturnSapScenario scenario, Guid key)
    {
        var origin = await scenario.LoadAsync(key);
        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            scenario.Service().ExecuteAsync(PurchaseReturnSapScenario.Request(origin, 40m), "tester"));
        Assert.False(await scenario.Db.Context.PurchaseInvoices.AnyAsync(i => i.PurchaseInvoiceOriginKey == key));
        return e;
    }

    private sealed class FailingReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public override Task<IReadOnlyList<SapPurchaseBaseLine>> ReadBaseLinesAsync(int purchaseDocEntry,
            CancellationToken ct = default) => throw new TimeoutException("SAP fora do ar");
    }
}
