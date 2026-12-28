using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Formatter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseFiscalReconciliations;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.PurchaseCoverage;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalCoverage;

using SiagroB1.Web.Actions.PurchaseFiscalReconciliations;

namespace SiagroB1.Application.Tests.PurchaseFiscalReconciliations;

/// <summary>
/// GAC-1226 A1, Tarefa 14: a Conciliação Fiscal de Compras com a cobertura de compra ligada lê e grava os vínculos de
/// compra (FISCAL_COVERAGE_LINKS, Side = Purchase); desligada (e no STANDALONE) segue na tabela antiga. O banco do
/// <see cref="PurchaseCoverageSeed"/> não tem o interceptor: o que se vê aqui é obra do serviço.
/// </summary>
public class PurchaseFiscalReconciliationCoverageTests
{
    private const int UsageCode = 1;
    private const string ForbiddenMessage = "Você não tem permissão para alterar a cobertura fiscal.";

    /// <summary>Regra do produtor sem SAP: decide pelo valor dado.</summary>
    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private static PurchaseFiscalReconciliationService Service(PurchaseCoverageSeed seed,
        FakeNfeNumberReservationService? reservation = null, bool? producer = null, string erp = "SAPB1", UnitOfWork? db = null)
    {
        var uow = db ?? seed.Db;
        return new PurchaseFiscalReconciliationService(uow, FinancialDocumentTestServices.FirmSync(uow, null, erp),
            TestConfiguration.Erp(erp), reservation ?? new FakeNfeNumberReservationService(),
            new PurchaseCoverageCarrierResolver(uow, producer is { } stays ? new FakeRuralProducerRule(stays) : null));
    }

    private static FiscalReconciliationPairDto Pair(PurchaseInvoiceItem line, StorageTransaction tx, decimal qty) =>
        new() { PurchaseInvoiceItemKey = line.Key!.Value, StorageTransactionKey = tx.Key, Quantity = qty };

    private static FiscalReconciliationFilter Filter() =>
        new() { CardCode = PurchaseCoverageSeed.Supplier, ItemCode = PurchaseCoverageSeed.Product, IncludeFullyLinked = true };

    private static async Task<(PurchaseInvoice Invoice, PurchaseInvoiceItem Line)> InvoiceAsync(
        PurchaseCoverageSeed seed, InvoiceStatus status = InvoiceStatus.Confirmed, decimal quantity = 30_000m)
    {
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(quantity, status: status);
        line.UsageCode = UsageCode;
        await seed.Db.SaveChangesAsync();
        return (invoice, line);
    }

    private static async Task SwitchOffAsync(PurchaseCoverageSeed seed)
    {
        var settings = await seed.Db.Context.SapIntegrationSettings.SingleAsync();
        settings.PurchaseCoverageEnabled = false;
        await seed.Db.SaveChangesAsync();
    }

    private static async Task<List<FinancialDocument>> FirmsAsync(PurchaseCoverageSeed seed, bool includeCancelled = false)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation &&
                        (includeCancelled || d.Status != FinancialDocumentStatus.Canceled))
            .ToListAsync();
    }

    private static async Task<StorageTransaction> TransactionAsync(PurchaseCoverageSeed seed, Guid key)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.StorageTransactions.AsNoTracking().SingleAsync(t => t.Key == key);
    }

    private static async Task StampAsync(PurchaseCoverageSeed seed, StorageTransaction tx)
    {
        tx.FiscalReconciledAt = DateTime.Now;
        tx.FiscalReconciledBy = "ana";
        await seed.Db.SaveChangesAsync();
    }

    // ------------------------------------------------------------------ chave desligada

    [Theory]
    [InlineData("SAPB1", false)]
    [InlineData("STANDALONE", true)]
    public async Task Key_off_service_is_unchanged(string erp, bool switchOn)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        if (!switchOn) await SwitchOffAsync(seed);
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var reservation = new FakeNfeNumberReservationService();
        var service = Service(seed, reservation, erp: erp);

        await service.SaveAsync([Pair(line, tx, 10_000m)], "ana");

        Assert.Equal(10_000m, (await seed.Db.Context.PurchaseFiscalReconciliations.AsNoTracking().SingleAsync()).Quantity);
        Assert.Empty(await seed.ReadLinksAsync());
        Assert.Equal(0, reservation.LockAttempts);
        var link = Assert.Single(await service.ListLinksAsync(tx.Key));
        Assert.Equal((null, null, null), (link.Amount, link.Status, link.ContractCode));
        Assert.Equal(10_000m, Assert.Single(await service.ListTransactionsAsync(Filter())).FiscalQuantity);

        await service.RemoveAsync(link.Key, "ana");
        Assert.Empty(seed.Db.Context.PurchaseFiscalReconciliations.AsNoTracking());
    }

    // ------------------------------------------------------------------ gravar

    [Fact]
    public async Task Save_creates_a_live_manual_link_with_contract_and_amount_and_its_firm()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageStatus.Active, FiscalCoverageOrigin.Manual, FiscalCoverageKind.Invoice),
            (link.Status, link.Origin, link.Kind));
        Assert.Equal((seed.Contract1.Key, tx.Key, line.Key), (link.PurchaseContractKey, link.StorageTransactionKey, link.PurchaseInvoiceItemKey));
        Assert.Equal((10_000m, 20_000m, "ana"), (link.Quantity, link.Amount, link.CreatedBy));
        Assert.Null(link.ReplacesLinkKey);
        Assert.Empty(seed.Db.Context.PurchaseFiscalReconciliations.AsNoTracking());
        Assert.Equal(link.Key, Assert.Single(await FirmsAsync(seed)).OriginKey);
    }

    [Fact]
    public async Task Save_on_pending_document_creates_a_pending_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, InvoiceStatus.Pending);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");

        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await seed.ReadLinksAsync()).Status);
        Assert.Empty(await FirmsAsync(seed));
    }

    [Fact]
    public async Task Amount_is_proportional_to_the_line_rounded_to_even()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, quantity: 3m);
        line.UnitPrice = 3.335m; // linha: 3 kg, R$ 10,005 → 10,00 (ToEven); 1 kg → 10,00 / 3 = 3,333… → 3,33
        await seed.Db.SaveChangesAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 1m);

        await Service(seed).SaveAsync([Pair(line, tx, 1m)], "ana");

        Assert.Equal(3.33m, Assert.Single(await seed.ReadLinksAsync()).Amount);
    }

    [Fact]
    public async Task Save_with_the_same_quantity_does_not_touch_the_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");
        var before = Assert.Single(await seed.ReadLinksAsync());

        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "bia");

        var after = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((before.Key, FiscalCoverageStatus.Active, "ana"), (after.Key, after.Status, after.CreatedBy));
    }

    [Fact]
    public async Task Save_with_another_quantity_reverses_and_recreates_replacing_the_old_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await StampAsync(seed, tx);
        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");
        var old = Assert.Single(await seed.ReadLinksAsync());

        await Service(seed).SaveAsync([Pair(line, tx, 8_000m)], "bia");

        var links = await seed.ReadLinksAsync();
        var reversed = Assert.Single(links, l => l.Key == old.Key);
        Assert.Equal((FiscalCoverageStatus.Reversed, PurchaseCoverageRules.RemovedInReconciliationReason, "bia", true),
            (reversed.Status, reversed.ReversalReason, reversed.ReversedBy, reversed.ReversedManually));
        var created = Assert.Single(links, l => l.Key != old.Key);
        Assert.Equal((FiscalCoverageStatus.Active, FiscalCoverageOrigin.Manual, old.Key, 8_000m, 16_000m, seed.Contract1.Key),
            (created.Status, created.Origin, created.ReplacesLinkKey, created.Quantity, created.Amount, created.PurchaseContractKey));
        var firm = Assert.Single(await FirmsAsync(seed));
        Assert.Equal(created.Key, firm.OriginKey);
        Assert.Contains(await FirmsAsync(seed, includeCancelled: true),
            f => f.OriginKey == old.Key && f.Status == FinancialDocumentStatus.Canceled);
        Assert.Null((await TransactionAsync(seed, tx.Key)).FiscalReconciledAt);
    }

    [Fact]
    public async Task Converted_system_link_is_reversed_and_replaced_by_a_manual_one()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var system = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        await Service(seed).SaveAsync([Pair(line, tx, 9_000m)], "bia");

        var links = await seed.ReadLinksAsync();
        Assert.Equal(FiscalCoverageStatus.Reversed, Assert.Single(links, l => l.Key == system.Key).Status);
        var created = Assert.Single(links, l => l.Key != system.Key);
        Assert.Equal((FiscalCoverageOrigin.Manual, system.Key, 9_000m), (created.Origin, created.ReplacesLinkKey, created.Quantity));
    }

    [Fact]
    public async Task Save_zero_reverses_with_the_reconciliation_reason_and_clears_the_stamp()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");
        await StampAsync(seed, tx);

        await Service(seed).SaveAsync([Pair(line, tx, 0m)], "bia");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, PurchaseCoverageRules.RemovedInReconciliationReason, true),
            (link.Status, link.ReversalReason, link.ReversedManually));
        Assert.Empty(await FirmsAsync(seed));
        Assert.Null((await TransactionAsync(seed, tx.Key)).FiscalReconciledAt);
    }

    [Fact]
    public async Task Remove_reverses_with_the_reconciliation_reason_cancels_the_firm_and_clears_the_stamp()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");
        await StampAsync(seed, tx);
        var key = Assert.Single(await seed.ReadLinksAsync()).Key;

        await Service(seed).RemoveAsync(key, "bia");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, PurchaseCoverageRules.RemovedInReconciliationReason, "bia", true),
            (link.Status, link.ReversalReason, link.ReversedBy, link.ReversedManually));
        Assert.Empty(await FirmsAsync(seed));
        Assert.Null((await TransactionAsync(seed, tx.Key)).FiscalReconciledAt);
    }

    [Fact]
    public async Task Remove_does_not_touch_a_contract_only_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var contractOnly = await seed.AddLinkAsync(line, seed.Contract1, 5_000m, 10_000m);

        await Assert.ThrowsAsync<NotFoundException>(() => Service(seed).RemoveAsync(contractOnly.Key, "bia"));

        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Fact]
    public async Task Line_can_be_redistributed_between_two_transactions_in_one_save()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        await Service(seed).SaveAsync([Pair(line, t1, 20_000m), Pair(line, t2, 10_000m)], "ana");

        await Service(seed).SaveAsync([Pair(line, t1, 10_000m), Pair(line, t2, 20_000m)], "bia");

        var live = (await seed.ReadLinksAsync()).Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal([(t1.Key, 10_000m, 20_000m), (t2.Key, 20_000m, 40_000m)],
            live.OrderBy(l => l.Quantity).Select(l => (l.StorageTransactionKey!.Value, l.Quantity, l.Amount)));
    }

    [Fact]
    public async Task Save_above_the_line_refuses_by_the_coverage_ceiling_and_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        var contractOnly = await seed.AddLinkAsync(line, seed.Contract2, 5_000m, 10_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed).SaveAsync([Pair(line, t1, 20_000m), Pair(line, t2, 10_000m)], "ana"));

        Assert.StartsWith("O vínculo passa do saldo da NF.", ex.Message);
        Assert.Equal(contractOnly.Key, Assert.Single(await seed.ReadLinksAsync()).Key);
    }

    /// <summary>Linha de 3 kg a R$ 10,00 (preço 3,335 → total 10,005 → 10,00 ToEven).</summary>
    private static async Task<PurchaseInvoiceItem> ThreeKgLineAsync(PurchaseCoverageSeed seed)
    {
        var (_, line) = await InvoiceAsync(seed, quantity: 3m);
        line.UnitPrice = 3.335m;
        await seed.Db.SaveChangesAsync();
        return line;
    }

    /// <summary>
    /// Fix 1: o R$ do vínculo novo é o que o validador espera (<see cref="FiscalCoverageRules.ProportionalAmount"/> sobre o
    /// SALDO da linha), não o proporcional à linha inteira: com um vínculo vivo de 1 kg a R$ 3,34 (resíduo de 1 centavo),
    /// o parcial leva R$ 3,33 e o que completa a linha leva o resto — a soma bate com o total da linha.
    /// </summary>
    [Fact]
    public async Task Partial_save_next_to_a_link_with_a_cent_residue_prices_by_the_balance_and_closes_the_line()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var line = await ThreeKgLineAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        var t3 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        await seed.AddLinkAsync(line, seed.Contract1, 1m, 3.34m, t1);

        await Service(seed).SaveAsync([Pair(line, t2, 1m)], "ana");
        Assert.Equal(FiscalCoverageRules.ProportionalAmount(3m, 10m, 1m, 3.34m, 1m),
            Assert.Single(await seed.ReadLinksAsync(), l => l.StorageTransactionKey == t2.Key).Amount);

        await Service(seed).SaveAsync([Pair(line, t3, 1m)], "ana");
        var live = (await seed.ReadLinksAsync()).Where(l => l.Status != FiscalCoverageStatus.Reversed).ToList();
        Assert.Equal(10m, live.Sum(l => l.Amount));
    }

    /// <summary>
    /// Fix 1: vínculo vivo fora da proporção da linha (ex.: documento pendente cujo preço mudou depois): 1 kg a R$ 4,00 numa
    /// linha de 3 kg a R$ 10,00. Gravar os 2 kg restantes em dois pares leva R$ 3,00 cada (saldo R$ 6,00 ÷ 2 kg), sem a
    /// recusa "O valor informado … não corresponde" numa tela em que o usuário não digita valor.
    /// </summary>
    [Fact]
    public async Task Save_next_to_an_off_proportion_link_prices_by_the_balance_without_refusal()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var line = await ThreeKgLineAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        var t3 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        await seed.AddLinkAsync(line, seed.Contract1, 1m, 4m, t1);

        await Service(seed).SaveAsync([Pair(line, t2, 1m), Pair(line, t3, 1m)], "ana");

        var created = (await seed.ReadLinksAsync()).Where(l => l.StorageTransactionKey != t1.Key).ToList();
        Assert.Equal([3m, 3m], created.Select(l => l.Amount));
    }

    /// <summary>
    /// Fix 2: uma linha (112 kg, R$ 9,70) cobrindo 9 romaneios numa só gravação. O preço encadeado (saldo da linha menos o que
    /// a gravação já pôs) dá R$ 2,84 aos 33 kg do 8º par; contra o banco sozinho o validador esperaria R$ 2,86 e recusaria.
    /// O validador agora vê o mesmo estado do preço: aceita, cada vínculo positivo e Σ R$ = total da linha.
    /// </summary>
    [Fact]
    public async Task Many_pairs_on_one_line_in_one_save_are_accepted_and_close_the_line_amount()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed, quantity: 112m);
        line.UnitPrice = 0.0866m;
        await seed.Db.SaveChangesAsync();
        decimal[] weights = [4m, 32m, 19m, 12m, 7m, 3m, 1m, 33m, 1m];
        var pairs = new List<FiscalReconciliationPairDto>();
        foreach (var kg in weights)
            pairs.Add(Pair(line, await seed.AddTransactionAsync(seed.Contract1, kg), kg));

        await Service(seed).SaveAsync(pairs, "ana");

        var links = await seed.ReadLinksAsync();
        Assert.Equal(9, links.Count);
        Assert.All(links, l => Assert.True(l.Amount > 0m));
        Assert.Equal(112m, links.Sum(l => l.Quantity));
        Assert.Equal(9.70m, links.Sum(l => l.Amount));
    }

    /// <summary>
    /// Fix 2: linha já consumida em R$ (vínculos anteriores levaram mais que a proporção) com kg sobrando: o vínculo novo
    /// sairia com R$ 0 (saldo zero) ou negativo. Recusa com mensagem de negócio e não grava nada.
    /// </summary>
    [Theory]
    [InlineData(10.00)]
    [InlineData(10.50)]
    public async Task Line_without_amount_balance_refuses_and_nothing_is_written(double takenAmount)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var line = await ThreeKgLineAsync(seed);
        var t1 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        var t2 = await seed.AddTransactionAsync(seed.Contract1, 1m);
        var existing = await seed.AddLinkAsync(line, seed.Contract1, 1m, (decimal)takenAmount, t1);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).SaveAsync([Pair(line, t2, 1m)], "ana"));

        Assert.StartsWith("Não há saldo em R$ na linha", ex.Message);
        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((existing.Key, FiscalCoverageStatus.Active), (link.Key, link.Status));
    }

    [Fact]
    public async Task Composed_firm_refuses_the_save_and_nothing_is_written()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");
        var firm = Assert.Single(await FirmsAsync(seed));
        seed.Db.Context.FinancialDocuments.Add(new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FN-PROV-1", CardCode = PurchaseCoverageSeed.Supplier,
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Provisional,
            Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31), NetAmount = 100_000m,
            OriginType = FinancialDocumentOrigin.PurchaseContractPriceFixation, OriginKey = Guid.NewGuid(),
            OriginDocNumber = seed.Contract1.Code, PurchaseContractKey = seed.Contract1.Key, BranchCode = "01",
            Currency = CurrencyType.Brl,
        });
        await seed.Db.SaveChangesAsync();
        var provisional = await seed.Db.Context.FinancialDocuments.SingleAsync(d => d.Code == "FN-PROV-1");
        seed.Db.Context.FinancialDocumentCompositions.Add(new FinancialDocumentComposition
            { Key = Guid.NewGuid(), ProvisionalDocumentKey = provisional.Key, ComposedDocumentKey = firm.Key, Amount = firm.NetAmount });
        await seed.Db.SaveChangesAsync();
        seed.Db.Context.ChangeTracker.Clear();
        var before = Assert.Single(await seed.ReadLinksAsync());

        await Assert.ThrowsAsync<DefaultException>(() => Service(seed).SaveAsync([Pair(line, tx, 8_000m)], "bia"));

        var after = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((before.Key, FiscalCoverageStatus.Active, 10_000m), (after.Key, after.Status, after.Quantity));
        Assert.Equal(firm.Key, Assert.Single(await FirmsAsync(seed)).Key);
    }

    [Fact]
    public async Task New_quantity_on_a_pair_split_by_the_conversion_refuses_and_both_links_stay_live()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 0m });
        await seed.Db.SaveChangesAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 6_000m, 12_000m, tx);
        await seed.AddLinkAsync(line, seed.Contract2, 4_000m, 8_000m, tx);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).SaveAsync([Pair(line, tx, 9_000m)], "ana"));

        Assert.Equal(
            $"O romaneio {tx.Code} está alocado em mais de um contrato: vincule pelo Documento de Entrada, escolhendo o contrato.",
            ex.Message);
        var links = await seed.ReadLinksAsync();
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal((FiscalCoverageStatus.Active, FiscalCoverageOrigin.System), (l.Status, l.Origin)));
    }

    // ------------------------------------------------------------------ contrato do vínculo

    [Fact]
    public async Task Line_contract_wins_when_the_transaction_is_allocated_in_it()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        line.PurchaseContractKey = seed.Contract2.Key;
        await seed.Db.SaveChangesAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 0m });
        await seed.Db.SaveChangesAsync();

        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");

        Assert.Equal(seed.Contract2.Key, Assert.Single(await seed.ReadLinksAsync()).PurchaseContractKey);
    }

    [Fact]
    public async Task Single_allocation_is_used_when_the_line_contract_is_another()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        line.PurchaseContractKey = seed.Contract2.Key;
        await seed.Db.SaveChangesAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        await Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana");

        Assert.Equal(seed.Contract1.Key, Assert.Single(await seed.ReadLinksAsync()).PurchaseContractKey);
    }

    [Fact]
    public async Task Transaction_in_two_contracts_and_line_without_contract_refuses()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 0m });
        await seed.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Service(seed).SaveAsync([Pair(line, tx, 10_000m)], "ana"));

        Assert.Equal(
            $"O romaneio {tx.Code} está alocado em mais de um contrato: vincule pelo Documento de Entrada, escolhendo o contrato.",
            ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    // ------------------------------------------------------------------ produtor e contranota

    [Fact]
    public async Task Counter_note_line_is_accepted()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        await Service(seed, producer: true).SaveAsync([Pair(noteLine, tx, 10_000m)], "ana");

        var link = Assert.Single(await seed.ReadLinksAsync());
        Assert.Equal((noteLine.Key, FiscalCoverageStatus.Active), (link.PurchaseInvoiceItemKey, link.Status));
    }

    [Fact]
    public async Task Producer_line_with_counter_note_refuses_naming_the_counter_note()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (note, _) = await seed.AddCounterNoteAsync(producer, producerLine);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, producer: true).SaveAsync([Pair(producerLine, tx, 10_000m)], "ana"));

        Assert.Equal($"A cobertura desta NF fica na contra-nota {note.InvoiceNumber}: vincule por ela.", ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Producer_line_without_counter_note_refuses_with_the_plan_message()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, producerLine) = await seed.AddProducerInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, producer: true).SaveAsync([Pair(producerLine, tx, 10_000m)], "ana"));

        Assert.Equal("Esta NF de produtor ainda não tem contra-nota: registre o plano de cobertura.", ex.Message);
    }

    // ------------------------------------------------------------------ trava

    [Fact]
    public async Task Busy_lock_refuses_and_writes_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(seed, new FakeNfeNumberReservationService { EmissionBusy = true }).SaveAsync([Pair(line, tx, 10_000m)], "ana"));

        Assert.Equal(FiscalCoverageManualGuard.BusyMessage, ex.Message);
        Assert.Empty(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Save_locks_every_document_once_in_key_order_and_releases()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (i1, l1) = await InvoiceAsync(seed, quantity: 10_000m);
        var (i2, l2) = await InvoiceAsync(seed, quantity: 10_000m);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        var reservation = new FakeNfeNumberReservationService { NonReentrant = true };

        await Service(seed, reservation).SaveAsync([Pair(l2, tx, 10_000m), Pair(l1, tx, 10_000m)], "ana");

        Assert.Equal(new[] { i1.Key, i2.Key }.Order().ToList(), reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Remove_locks_the_document_of_the_link()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var reservation = new FakeNfeNumberReservationService();

        await Service(seed, reservation).RemoveAsync(link.Key, "ana");

        Assert.Equal([invoice.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Fact]
    public async Task Missing_lock_dependency_fails_loudly_with_the_switch_on()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var service = new PurchaseFiscalReconciliationService(seed.Db, FinancialDocumentTestServices.FirmSync(seed.Db, null, "SAPB1"),
            TestConfiguration.Erp("SAPB1"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync([Pair(line, tx, 10_000m)], "ana"));
        Assert.Empty(await seed.ReadLinksAsync());
    }

    // ------------------------------------------------------------------ listas

    [Fact]
    public async Task Lists_read_the_live_links_with_amount_status_and_contract()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var (_, pendingLine) = await InvoiceAsync(seed, InvoiceStatus.Pending, 5_000m);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        await seed.AddLinkAsync(pendingLine, seed.Contract1, 5_000m, 10_000m, tx, FiscalCoverageStatus.Pending);
        await seed.AddLinkAsync(line, seed.Contract1, 1_000m, 2_000m, tx, FiscalCoverageStatus.Reversed);
        await seed.AddLinkAsync(line, seed.Contract2, 3_000m, 6_000m); // só de contrato: fora da tela
        await seed.AddReconciliationAsync(line, tx, 7_777m);           // tabela antiga: ignorada com a chave ligada
        var service = Service(seed);

        var row = Assert.Single(await service.ListTransactionsAsync(Filter()));
        Assert.Equal(15_000m, row.FiscalQuantity);
        Assert.Equal(
            [(10_000m, 20_000m, "Ativo", "PC-1"), (5_000m, 10_000m, "Pendente", "PC-1")],
            row.Links.OrderByDescending(l => l.Quantity).Select(l => (l.Quantity, l.Amount!.Value, l.Status!, l.ContractCode!)));
        Assert.Equal(2, (await service.ListLinksAsync(tx.Key)).Count);

        var lines = await service.ListInvoiceLinesAsync(Filter());
        Assert.Equal(13_000m, Assert.Single(lines, l => l.PurchaseInvoiceItemKey == line.Key).LinkedQuantity);
    }

    /// <summary>
    /// Revisão final I1: o plano de cobertura conta no teto da linha do produtor; o "vinculado" da lista de NFs (e da linha
    /// "NF livre" do relatório, que lê a mesma consulta) conta os planos junto dos vínculos vivos.
    /// </summary>
    [Fact]
    public async Task Invoice_lines_count_the_plans_of_the_producer_line_as_linked()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, producerLine) = await seed.AddProducerInvoiceAsync();
        await seed.AddPlanAsync(producerLine, seed.Contract1, 12_000m, 24_000m);
        await seed.AddPlanAsync(producerLine, seed.Contract2, 3_000m, 6_000m);

        var lines = await Service(seed).ListInvoiceLinesAsync(Filter());

        Assert.Equal(15_000m, Assert.Single(lines, l => l.PurchaseInvoiceItemKey == producerLine.Key).LinkedQuantity);
    }

    [Fact]
    public void Coverage_invoice_lines_sum_the_plans_in_the_database()
    {
        using var ctx = new SiagroB1.Infra.Context.AppDbContext(new DbContextOptionsBuilder<SiagroB1.Infra.Context.AppDbContext>()
            .UseSqlServer("Server=model-inspection-only;Database=none").Options);

        var lines = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationQuery.InvoiceLinesBase(ctx, Filter(), ["F0001"], coverage: true)
            .ToQueryString();

        Assert.Contains("PURCHASE_COVERAGE_PLANS", lines);
    }

    [Fact]
    public async Task Invoice_lines_hide_the_producer_note_with_a_valid_counter_note_and_show_the_counter_note()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);
        var (lonely, lonelyLine) = await seed.AddProducerInvoiceAsync();
        var (_, deadNoteLine) = await seed.AddCounterNoteAsync(lonely, lonelyLine, nfeStatus: NfeStatus.Cancelled);

        var keys = (await Service(seed).ListInvoiceLinesAsync(Filter())).Select(l => l.PurchaseInvoiceItemKey).ToList();

        Assert.Contains(noteLine.Key!.Value, keys);
        Assert.DoesNotContain(producerLine.Key!.Value, keys);
        Assert.Contains(lonelyLine.Key!.Value, keys);
        Assert.DoesNotContain(deadNoteLine.Key!.Value, keys);
    }

    [Fact]
    public async Task Invoice_lines_with_the_switch_off_keep_hiding_counter_notes()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await SwitchOffAsync(seed);
        var (producer, producerLine) = await seed.AddProducerInvoiceAsync();
        var (_, noteLine) = await seed.AddCounterNoteAsync(producer, producerLine);

        var keys = (await Service(seed).ListInvoiceLinesAsync(Filter())).Select(l => l.PurchaseInvoiceItemKey).ToList();

        Assert.Contains(producerLine.Key!.Value, keys);
        Assert.DoesNotContain(noteLine.Key!.Value, keys);
    }

    [Fact]
    public async Task Suggest_works_over_the_coverage_links()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 20_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 5_000m, 10_000m, tx);
        await seed.AddLinkAsync(line, seed.Contract2, 20_000m, 40_000m); // só de contrato: consome a linha

        var pair = Assert.Single(await Service(seed).SuggestAsync([line.Key!.Value], [tx.Key]));

        Assert.Equal((5_000m, 10_000m), (pair.CurrentQuantity, pair.Quantity));
    }

    /// <summary>
    /// GAC-1226 parte B, spec §7.3: a NF mãe não cobre entrega. O romaneio mostra e oferece só o que as remessas cobrem, mesmo
    /// que exista um vínculo da mãe com romaneio (a gravação não deixa criar); a linha da mãe segue consumida (teto da linha).
    /// </summary>
    [Fact]
    public async Task Mother_links_are_not_fiscal_quantity_of_a_delivery_but_consume_the_line()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (mother, motherLine) = await InvoiceAsync(seed, quantity: 100_000m);
        mother.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        var (_, line) = await seed.AddRemittanceAsync(mother, 70_000m);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 70_000m);
        var onlyMother = await seed.AddTransactionAsync(seed.Contract1, 8_000m);
        await seed.AddLinkAsync(motherLine, seed.Contract1, 85_000m, 170_000m, kind: FiscalCoverageKind.FutureDeliveryInvoice);
        await seed.AddLinkAsync(motherLine, seed.Contract1, 7_000m, 14_000m, tx, kind: FiscalCoverageKind.FutureDeliveryInvoice);
        await seed.AddLinkAsync(motherLine, seed.Contract1, 8_000m, 16_000m, onlyMother, kind: FiscalCoverageKind.FutureDeliveryInvoice);
        await seed.AddLinkAsync(line, seed.Contract1, 60_000m, 120_000m, tx);
        var service = Service(seed);

        var row = Assert.Single(await service.ListTransactionsAsync(Filter()), t => t.Key == tx.Key);
        Assert.Equal((70_000m, 60_000m), (row.PhysicalQuantity, row.FiscalQuantity));
        Assert.Equal(60_000m, Assert.Single(await service.ListLinksAsync(tx.Key)).Quantity);

        // Saldo da entrega 10 t e da linha da remessa 10 t: a sugestão completa a entrega.
        var pair = Assert.Single(await service.SuggestAsync([line.Key!.Value], [tx.Key]));
        Assert.Equal((60_000m, 70_000m), (pair.CurrentQuantity, pair.Quantity));

        Assert.Equal(100_000m, Assert.Single(await service.ListInvoiceLinesAsync(Filter()),
            l => l.PurchaseInvoiceItemKey == motherLine.Key).LinkedQuantity);

        await Assert.ThrowsAsync<DefaultException>(() => service.ConfirmAsync(onlyMother.Key, "ana"));
    }

    [Fact]
    public async Task Confirm_accepts_a_transaction_linked_only_in_the_coverage()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);

        await Service(seed).ConfirmAsync(tx.Key, "ana");

        Assert.Equal("ana", (await TransactionAsync(seed, tx.Key)).FiscalReconciledBy);
    }

    /// <summary>As consultas da chave ligada traduzem para SQL Server (o InMemory aceitaria LINQ não traduzível).</summary>
    [Fact]
    public void Coverage_queries_translate_to_sql()
    {
        using var ctx = new SiagroB1.Infra.Context.AppDbContext(new DbContextOptionsBuilder<SiagroB1.Infra.Context.AppDbContext>()
            .UseSqlServer("Server=model-inspection-only;Database=none").Options);
        var filter = Filter();
        filter.ContractCode = "PC-1";
        filter.DateFrom = DateTime.Today;
        filter.DateTo = DateTime.Today;

        var links = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationQuery.LinksQuery(ctx, [Guid.NewGuid()], coverage: true).ToQueryString();
        var lines = SiagroB1.Infra.Queries.PurchaseFiscalReconciliationQuery.InvoiceLinesBase(ctx, filter, ["F0001"], coverage: true).ToQueryString();

        Assert.Contains("FISCAL_COVERAGE_LINKS", links);
        Assert.DoesNotContain("PURCHASE_FISCAL_RECONCILIATIONS", links);
        Assert.Contains("FISCAL_COVERAGE_LINKS", lines);
        Assert.DoesNotContain("PURCHASE_FISCAL_RECONCILIATIONS", lines);
    }

    // ------------------------------------------------------------------ permissão (controller)

    private static PurchaseFiscalReconciliationActionsController Controller(PurchaseCoverageSeed seed, params string[] granted)
    {
        var summary = new FiscalCoverageSummaryService(seed.Db.Context, new SalesContractsFixedVolumeService(seed.Db.Context),
            TestConfiguration.Erp("SAPB1"), new FakeUserPermissions(granted));
        return new PurchaseFiscalReconciliationActionsController(Service(seed), summary)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ana")], "test")),
                },
            },
        };
    }

    private static ODataActionParameters SaveParameters(PurchaseInvoiceItem line, StorageTransaction tx, double quantity) => new()
    {
        ["InvoiceItemKeys"] = new List<Guid> { line.Key!.Value }, ["TransactionKeys"] = new List<Guid> { tx.Key },
        ["Quantities"] = new List<double> { quantity },
    };

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };

    [Fact]
    public async Task Save_and_remove_without_the_permission_answer_403_and_write_nothing()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var link = await seed.AddLinkAsync(line, seed.Contract1, 10_000m, 20_000m, tx);
        var controller = Controller(seed);

        var save = await controller.Save(SaveParameters(line, tx, 5_000d));
        var remove = await controller.Remove(new ODataActionParameters { ["Key"] = link.Key });

        Assert.Equal((403, 403), (StatusOf(save), StatusOf(remove)));
        Assert.Equal(ForbiddenMessage, ((ObjectResult)save).Value);
        Assert.Equal(ForbiddenMessage, ((ObjectResult)remove).Value);
        Assert.Equal(FiscalCoverageStatus.Active, Assert.Single(await seed.ReadLinksAsync()).Status);
    }

    [Fact]
    public async Task Save_with_the_permission_writes()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);

        var result = await Controller(seed, PermissionCodes.FiscalCoverageManage).Save(SaveParameters(line, tx, 10_000d));

        Assert.Equal(204, StatusOf(result));
        Assert.Single(await seed.ReadLinksAsync());
    }

    [Fact]
    public async Task Save_and_remove_with_the_switch_off_need_no_permission()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await SwitchOffAsync(seed);
        var (_, line) = await InvoiceAsync(seed);
        var tx = await seed.AddTransactionAsync(seed.Contract1, 10_000m);
        var controller = Controller(seed);

        Assert.Equal(204, StatusOf(await controller.Save(SaveParameters(line, tx, 10_000d))));
        var key = (await seed.Db.Context.PurchaseFiscalReconciliations.AsNoTracking().SingleAsync()).Key;
        Assert.Equal(204, StatusOf(await controller.Remove(new ODataActionParameters { ["Key"] = key })));
    }
}
