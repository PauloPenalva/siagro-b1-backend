using SiagroB1.Application.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

public class PurchaseCoverageCarrierResolverTests
{
    /// <summary>Regra do produtor sem SAP: decide pelo valor dado.</summary>
    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private static PurchaseCoverageCarrierResolver Resolver(PurchaseCoverageSeed seed, bool? producer = null) =>
        new(seed.Db, producer is { } stays ? new FakeRuralProducerRule(stays) : null);

    private static string Doc(PurchaseInvoice i) => $"{i.TaxDocumentNumber}-{i.TaxDocumentSeries}";

    [Fact]
    public async Task Common_third_party_carries_itself()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync();

        var carrier = await Resolver(seed, producer: false).ResolveAsync(invoice);

        Assert.Equal(new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.Self, null, null), carrier);
    }

    [Fact]
    public async Task Without_the_producer_rule_it_carries_itself()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync();

        Assert.Equal(PurchaseCoverageCarrierKind.Self, (await Resolver(seed).ResolveAsync(invoice)).Kind);
    }

    [Fact]
    public async Task Counter_note_carries_itself_even_when_the_rule_says_producer()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (note, _) = await seed.AddCounterNoteAsync(producer, producerLine);

        var carrier = await Resolver(seed, producer: true).ResolveAsync(note);

        Assert.Equal(PurchaseCoverageCarrierKind.Self, carrier.Kind);
    }

    [Fact]
    public async Task Producer_that_stays_in_siagro_with_a_valid_counter_note_is_carried_by_it()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (note, _) = await seed.AddCounterNoteAsync(producer, producerLine);

        var carrier = await Resolver(seed, producer: true).ResolveAsync(producer);

        Assert.Equal(new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.CounterNote, note.Key, note.InvoiceNumber), carrier);
    }

    [Fact]
    public async Task Producer_with_only_a_cancelled_counter_note_goes_to_the_plan()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        await seed.AddCounterNoteAsync(producer, producerLine, nfeStatus: NfeStatus.Cancelled);

        Assert.Equal(PurchaseCoverageCarrierKind.Plan, (await Resolver(seed, producer: true).ResolveAsync(producer)).Kind);
    }

    [Fact]
    public async Task Producer_without_counter_note_goes_to_the_plan()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, _) = await seed.AddProducerInvoiceAsync();

        var carrier = await Resolver(seed, producer: true).ResolveAsync(producer);

        Assert.Equal(new PurchaseCoverageCarrier(PurchaseCoverageCarrierKind.Plan, null, null), carrier);
    }

    [Fact]
    public async Task Producer_that_does_not_stay_in_siagro_carries_itself()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        await seed.AddCounterNoteAsync(producer, producerLine);

        Assert.Equal(PurchaseCoverageCarrierKind.Self, (await Resolver(seed, producer: false).ResolveAsync(producer)).Kind);
    }

    [Fact]
    public async Task Pending_own_document_that_is_not_a_counter_note_carries_itself()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Pending);
        invoice.IssuerType = DocumentIssuerType.Own;

        Assert.Equal(PurchaseCoverageCarrierKind.Self, (await Resolver(seed, producer: false).ResolveAsync(invoice)).Kind);
    }

    [Fact]
    public async Task Value_complement_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.ValueComplement);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Resolver(seed, producer: false).ResolveAsync(invoice));

        Assert.Equal($"O documento {Doc(invoice)} é complemento de valor: não se concilia com romaneio; o título nasce na confirmação.", ex.Message);
    }

    [Fact]
    public async Task Icms_complement_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.IcmsComplement);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Resolver(seed, producer: false).ResolveAsync(invoice));

        Assert.Equal($"O documento {Doc(invoice)} é complemento de ICMS: não se concilia com romaneio.", ex.Message);
    }

    [Fact]
    public async Task Custody_note_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync();
        invoice.CustodyStorageTransactionKey = Guid.NewGuid();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Resolver(seed, producer: false).ResolveAsync(invoice));

        Assert.Equal($"A NF {Doc(invoice)} é nota de custódia de armazenagem, não NF de venda do fornecedor.", ex.Message);
    }

    [Fact]
    public async Task Cancelled_document_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync(status: InvoiceStatus.Cancelled);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Resolver(seed, producer: false).ResolveAsync(invoice));

        Assert.Equal($"O documento de entrada {Doc(invoice)} está cancelado e não pode ser conciliado.", ex.Message);
    }

    /// <summary>
    /// Revisão final: em SAPB1 a regra do produtor rural sempre é registrada; sem ela o resolvedor responderia "a própria
    /// linha" para a NF de produtor. Falha alto em vez de responder errado. Fora do SAPB1 (ou sem configuração), segue Self.
    /// </summary>
    [Fact]
    public async Task Missing_producer_rule_in_sapb1_fails_loudly()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, _) = await seed.AddThirdPartyInvoiceAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PurchaseCoverageCarrierResolver(seed.Db, null, TestConfiguration.Erp("SAPB1")).ResolveAsync(invoice));
        Assert.Equal(PurchaseCoverageCarrierKind.Self,
            (await new PurchaseCoverageCarrierResolver(seed.Db, null, TestConfiguration.Erp("STANDALONE")).ResolveAsync(invoice)).Kind);
    }
}
