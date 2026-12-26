using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Models;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

/// <summary>
/// GAC-1226 A1, tarefa 13 (desenho §9): ao ligar a cobertura de compra, cada linha da Conciliação Fiscal de Compras
/// antiga vira vínculo de compra (kg e R$, com contrato), ou plano de cobertura na NF de produtor sem contra-nota, com a
/// MESMA chave — o firme de hoje (OriginKey = chave antiga) passa a ser o do vínculo. Idempotente pela chave.
/// </summary>
public class PurchaseCoverageConversionTests
{
    private const int UsageCode = 1;
    private static readonly DateTime OldCreatedAt = new(2026, 10, 10, 8, 30, 0);

    private sealed class FakeRuralProducerRule(bool staysInSiagro)
        : SapRuralProducerNoteRule(null!, null!, null!, NullLogger<SapRuralProducerNoteRule>.Instance)
    {
        public override Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice) => Task.FromResult(staysInSiagro);
    }

    private sealed record Scenario(
        PurchaseCoverageSeed Seed, FakeDocNumberSequenceService Numbers, PurchaseInvoice Invoice, PurchaseInvoiceItem Line);

    // ---------- montagem ----------

    /// <summary>NF de terceiro de 30.000 kg × R$ 2,00 = R$ 60.000,00, com natureza e (padrão) contrato PC-1 na linha.</summary>
    private static async Task<Scenario> ScenarioAsync(InvoiceStatus status = InvoiceStatus.Confirmed, bool lineContract = true)
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(status: status);
        line.UsageCode = UsageCode;
        line.PurchaseContractKey = lineContract ? seed.Contract1.Key : null;
        await seed.Db.SaveChangesAsync();
        return new Scenario(seed, new FakeDocNumberSequenceService(), invoice, line);
    }

    /// <summary>Linha da conciliação antiga, com autor e data de criação gravados.</summary>
    private static async Task<PurchaseFiscalReconciliation> OldRowAsync(PurchaseCoverageSeed seed, PurchaseInvoiceItem line,
        StorageTransaction tx, decimal kg, string? createdBy = "ana")
    {
        var row = await seed.AddReconciliationAsync(line, tx, kg);
        row.CreatedAt = OldCreatedAt;
        row.CreatedBy = createdBy;
        await seed.Db.SaveChangesAsync();
        return row;
    }

    /// <summary>O firme de hoje da linha antiga, nascido pelo caminho antigo (contrato da LINHA).</summary>
    private static async Task<FinancialDocument> OldFirmAsync(Scenario s, PurchaseFiscalReconciliation row)
    {
        await FinancialDocumentTestServices.FirmSync(s.Seed.Db, s.Numbers, "SAPB1").EnqueueSyncAsync(row, "ana");
        await s.Seed.Db.SaveChangesAsync();
        return Assert.Single(Firms(s.Seed), f => f.OriginKey == row.Key);
    }

    private static PurchaseCoverageConversionService Conversion(Scenario s, bool? producer = null, string erp = "SAPB1",
        ILogger<PurchaseCoverageConversionService>? logger = null, FakeNfeNumberReservationService? reservation = null)
    {
        // Como outro escopo de DI: nada da semeadura fica rastreado.
        s.Seed.Db.Context.ChangeTracker.Clear();
        return new PurchaseCoverageConversionService(s.Seed.Db.Context, TestConfiguration.Erp(erp),
            reservation ?? new FakeNfeNumberReservationService { NonReentrant = true },
            new PurchaseCoverageCarrierResolver(s.Seed.Db, producer is { } stays ? new FakeRuralProducerRule(stays) : null),
            FinancialDocumentTestServices.FirmSync(s.Seed.Db, s.Numbers, "SAPB1"), logger);
    }

    private static List<FinancialDocument> Firms(PurchaseCoverageSeed seed)
    {
        using var fresh = seed.FreshContext();
        return fresh.FinancialDocuments.AsNoTracking()
            .Where(d => d.OriginType == FinancialDocumentOrigin.PurchaseFiscalReconciliation)
            .ToList();
    }

    private static async Task<List<PurchaseCoveragePlan>> ReadPlansAsync(PurchaseCoverageSeed seed)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.PurchaseCoveragePlans.AsNoTracking().ToListAsync();
    }

    private static async Task<int> OldRowCountAsync(PurchaseCoverageSeed seed)
    {
        await using var fresh = seed.FreshContext();
        return await fresh.PurchaseFiscalReconciliations.CountAsync();
    }

    private static string Document(PurchaseInvoice invoice) => $"{invoice.TaxDocumentNumber}-{invoice.TaxDocumentSeries}";

    // ---------- conversão simples ----------

    [Fact]
    public async Task Converts_the_old_row_keeping_key_author_date_and_the_firm_with_the_same_value()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        var link = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Equal((row.Key, FiscalCoverageSide.Purchase, FiscalCoverageKind.Invoice, FiscalCoverageOrigin.System,
                FiscalCoverageStatus.Active),
            (link.Key, link.Side, link.Kind, link.Origin, link.Status));
        Assert.Equal((s.Line.Key, s.Seed.Contract1.Key, (Guid?)tx.Key, 10_000m, 20_000m),
            (link.PurchaseInvoiceItemKey, link.PurchaseContractKey, link.StorageTransactionKey, link.Quantity, link.Amount));
        Assert.Equal((OldCreatedAt, "ana"), (link.CreatedAt, link.CreatedBy));
        Assert.Null(link.ReplacesLinkKey);

        // O firme de hoje é o do vínculo: mesma chave, número, valor e carimbos.
        var kept = Assert.Single(Firms(s.Seed));
        Assert.Equal((firm.Key, firm.Code, 20_000m, FinancialDocumentStatus.Open, firm.UpdatedAt, firm.UpdatedBy),
            (kept.Key, kept.Code, kept.NetAmount, kept.Status, kept.UpdatedAt, kept.UpdatedBy));
        // A tabela antiga fica como histórico.
        Assert.Equal(1, await OldRowCountAsync(s.Seed));
    }

    [Fact]
    public async Task Null_author_becomes_the_conversion_user()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m, createdBy: null);

        await Conversion(s).ExecuteAsync();

        Assert.Equal(PurchaseCoverageRules.ConversionUser, Assert.Single(await s.Seed.ReadLinksAsync()).CreatedBy);
    }

    [Fact]
    public async Task Kg_with_six_places_is_rounded_to_three()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 12.345678m);

        await Conversion(s).ExecuteAsync();

        var link = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Equal((12.346m, 24.69m), (link.Quantity, link.Amount));
    }

    // ---------- contrato ----------

    [Fact]
    public async Task Romaneio_not_allocated_in_the_line_contract_takes_the_contract_of_its_allocation()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract2, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        Assert.Equal(s.Seed.Contract2.Key, Assert.Single(await s.Seed.ReadLinksAsync()).PurchaseContractKey);
    }

    /// <summary>Desenho §15.4: o firme é do contrato do VÍNCULO. O de hoje nasceu no contrato da linha (PC-1) e muda para o PC-2.</summary>
    [Fact]
    public async Task Firm_born_in_the_line_contract_moves_to_the_contract_of_the_link()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract2, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);
        Assert.Equal(s.Seed.Contract1.Key, firm.PurchaseContractKey);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        var moved = Assert.Single(Firms(s.Seed));
        Assert.Equal((firm.Key, firm.Code, s.Seed.Contract2.Key, "PC-2", 20_000m, FinancialDocumentStatus.Open),
            (moved.Key, moved.Code, moved.PurchaseContractKey, moved.OriginDocNumber, moved.NetAmount, moved.Status));
        await using var fresh = s.Seed.FreshContext();
        var log = Assert.Single(await fresh.FinancialDocumentChangeLogs.AsNoTracking()
            .Where(l => l.FinancialDocumentKey == firm.Key).ToListAsync());
        Assert.Equal((FinancialDocumentChangeLogFields.Contract, "PC-1", "PC-2", PurchaseCoverageRules.ConversionUser),
            (log.Field, log.OldValue, log.NewValue, log.ChangedBy));
    }

    /// <summary>Rateio em que a maior parte NÃO é o contrato do firme de hoje: o firme vai com a chave original para o PC-2.</summary>
    [Fact]
    public async Task Split_with_the_larger_share_in_another_contract_moves_the_original_firm_with_it()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);
        s.Line.PurchaseContractKey = null;
        (await s.Seed.Db.Context.PurchaseContractsAllocations.SingleAsync(a => a.StorageTransactionKey == tx.Key)).Volume = 4_000m;
        s.Seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = s.Seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 6_000m });
        await s.Seed.Db.SaveChangesAsync();

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        var links = await s.Seed.ReadLinksAsync();
        var original = Assert.Single(links, l => l.Key == row.Key);
        Assert.Equal((s.Seed.Contract2.Key, 6_000m, 12_000m), (original.PurchaseContractKey, original.Quantity, original.Amount));
        var sibling = Assert.Single(links, l => l.Key != row.Key);
        Assert.Equal((s.Seed.Contract1.Key, 4_000m, 8_000m), (sibling.PurchaseContractKey, sibling.Quantity, sibling.Amount));

        var firms = Firms(s.Seed);
        var moved = Assert.Single(firms, f => f.OriginKey == row.Key);
        Assert.Equal((firm.Key, firm.Code, s.Seed.Contract2.Key, "PC-2", 12_000m),
            (moved.Key, moved.Code, moved.PurchaseContractKey, moved.OriginDocNumber, moved.NetAmount));
        var born = Assert.Single(firms, f => f.OriginKey == sibling.Key);
        Assert.Equal((s.Seed.Contract1.Key, "PC-1", 8_000m), (born.PurchaseContractKey, born.OriginDocNumber, born.NetAmount));
    }

    /// <summary>Firme composto que teria de mudar de contrato recusa: a linha fica sem converter (log) e a rodada segue.</summary>
    [Fact]
    public async Task Composed_firm_that_would_change_contract_leaves_its_row_unconverted()
    {
        var s = await ScenarioAsync();
        var healthyTx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 5_000m);
        var healthy = await OldRowAsync(s.Seed, s.Line, healthyTx, 5_000m);
        await OldFirmAsync(s, healthy);
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract2, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);
        await ComposeAsync(s, firm);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(1, await Conversion(s, logger: logger).ExecuteAsync());

        Assert.Equal(healthy.Key, Assert.Single(await s.Seed.ReadLinksAsync()).Key);
        var kept = Assert.Single(Firms(s.Seed), f => f.OriginKey == row.Key);
        Assert.Equal((s.Seed.Contract1.Key, 20_000m), (kept.PurchaseContractKey, kept.NetAmount));
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains($"romaneio {tx.Code}", entry.Message);
        Assert.Contains("já está composto", entry.Message);
    }

    private static async Task ComposeAsync(Scenario s, FinancialDocument firm)
    {
        var provisional = new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = $"FN-PROV-{Guid.NewGuid():N}"[..16], CardCode = PurchaseCoverageSeed.Supplier,
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Provisional,
            Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31), NetAmount = 100_000m,
            OriginType = FinancialDocumentOrigin.PurchaseContractPriceFixation, OriginKey = Guid.NewGuid(),
            OriginDocNumber = s.Seed.Contract1.Code, PurchaseContractKey = s.Seed.Contract1.Key, BranchCode = "01",
            Currency = CurrencyType.Brl,
        };
        s.Seed.Db.Context.FinancialDocuments.Add(provisional);
        s.Seed.Db.Context.FinancialDocumentCompositions.Add(new FinancialDocumentComposition
            { Key = Guid.NewGuid(), ProvisionalDocumentKey = provisional.Key, ComposedDocumentKey = firm.Key, Amount = firm.NetAmount });
        await s.Seed.Db.SaveChangesAsync();
    }

    /// <summary>Contrato com volume líquido alocado zero (alocação e estorno) não leva parte do rateio.</summary>
    [Fact]
    public async Task Contract_with_non_positive_net_allocation_gets_no_share()
    {
        var s = await ScenarioAsync(lineContract: false);
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        s.Seed.Db.Context.PurchaseContractsAllocations.AddRange(
            new PurchaseContractAllocation { Key = Guid.NewGuid(), PurchaseContractKey = s.Seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 4_000m },
            new PurchaseContractAllocation { Key = Guid.NewGuid(), PurchaseContractKey = s.Seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = -4_000m });
        await s.Seed.Db.SaveChangesAsync();
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        var link = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Equal((row.Key, s.Seed.Contract1.Key, 10_000m, 20_000m),
            (link.Key, link.PurchaseContractKey, link.Quantity, link.Amount));
    }

    [Fact]
    public async Task Romaneio_with_only_non_positive_allocations_and_line_without_contract_stays_unconverted()
    {
        var s = await ScenarioAsync(lineContract: false);
        var tx = await s.Seed.AddTransactionAsync(null, 10_000m);
        s.Seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = s.Seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = -4_000m });
        await s.Seed.Db.SaveChangesAsync();
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(0, await Conversion(s, logger: logger).ExecuteAsync());

        Assert.Empty(await s.Seed.ReadLinksAsync());
        Assert.Contains($"romaneio {tx.Code}", Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning).Message);
    }

    [Fact]
    public async Task Romaneio_in_two_contracts_and_line_without_contract_splits_by_allocation_volume()
    {
        // O firme nasceu quando a linha tinha o PC-1; depois a linha ficou sem contrato e o romaneio foi rateado.
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);
        s.Line.PurchaseContractKey = null;
        (await s.Seed.Db.Context.PurchaseContractsAllocations.SingleAsync(a => a.StorageTransactionKey == tx.Key)).Volume = 6_000m;
        s.Seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = s.Seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 4_000m });
        await s.Seed.Db.SaveChangesAsync();

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        var links = await s.Seed.ReadLinksAsync();
        Assert.Equal(2, links.Count);
        var original = Assert.Single(links, l => l.Key == row.Key);
        Assert.Equal((s.Seed.Contract1.Key, 6_000m, 12_000m, FiscalCoverageStatus.Active),
            (original.PurchaseContractKey, original.Quantity, original.Amount, original.Status));
        var sibling = Assert.Single(links, l => l.Key != row.Key);
        Assert.Equal((s.Seed.Contract2.Key, 4_000m, 8_000m, FiscalCoverageStatus.Active, (Guid?)tx.Key),
            (sibling.PurchaseContractKey, sibling.Quantity, sibling.Amount, sibling.Status, sibling.StorageTransactionKey));
        Assert.Null(sibling.ReplacesLinkKey);
        Assert.Equal((OldCreatedAt, "ana", FiscalCoverageOrigin.System), (sibling.CreatedAt, sibling.CreatedBy, sibling.Origin));

        // Firme original recalculado (mesmo título); a parte nova ganha firme próprio no PC-2.
        var firms = Firms(s.Seed);
        Assert.Equal(2, firms.Count);
        var recalculated = Assert.Single(firms, f => f.OriginKey == row.Key);
        Assert.Equal((firm.Key, firm.Code, 12_000m, FinancialDocumentStatus.Open),
            (recalculated.Key, recalculated.Code, recalculated.NetAmount, recalculated.Status));
        var born = Assert.Single(firms, f => f.OriginKey == sibling.Key);
        Assert.Equal((8_000m, s.Seed.Contract2.Key, FinancialDocumentStatus.Open),
            (born.NetAmount, born.PurchaseContractKey, born.Status));

        // Idempotente: a chave original está gravada, as partes não se repetem.
        await AssertNoCandidatesAsync(s.Seed);
        Assert.Equal(0, await Conversion(s).ExecuteAsync());
        Assert.Equal(2, (await s.Seed.ReadLinksAsync()).Count);
        Assert.Equal(2, Firms(s.Seed).Count);
    }

    [Fact]
    public async Task Romaneio_without_allocation_and_line_without_contract_stays_unconverted_and_is_logged()
    {
        var s = await ScenarioAsync(lineContract: false);
        var tx = await s.Seed.AddTransactionAsync(null, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(0, await Conversion(s, logger: logger).ExecuteAsync());

        Assert.Empty(await s.Seed.ReadLinksAsync());
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"NF {Document(s.Invoice)}", entry.Message);
        Assert.Contains($"romaneio {tx.Code}", entry.Message);
    }

    // ---------- situação ----------

    [Fact]
    public async Task Pending_document_gives_a_pending_link_and_keeps_the_firm()
    {
        var s = await ScenarioAsync(InvoiceStatus.Pending);
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        Assert.Equal(FiscalCoverageStatus.Pending, Assert.Single(await s.Seed.ReadLinksAsync()).Status);
        var kept = Assert.Single(Firms(s.Seed));
        Assert.Equal((firm.Key, 20_000m, FinancialDocumentStatus.Open, firm.UpdatedAt),
            (kept.Key, kept.NetAmount, kept.Status, kept.UpdatedAt));
    }

    [Fact]
    public async Task Document_with_cancelled_nfe_gives_a_reversed_link()
    {
        var s = await ScenarioAsync();
        s.Invoice.NfeStatus = NfeStatus.Cancelled;
        await s.Seed.Db.SaveChangesAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        var link = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Equal((FiscalCoverageStatus.Reversed, "NF cancelada", PurchaseCoverageRules.ConversionUser, false),
            (link.Status, link.ReversalReason, link.ReversedBy, link.ReversedManually));
        Assert.NotNull(link.ReversedAt);
    }

    // ---------- produtor rural que fica no Siagro ----------

    private static async Task<(Scenario S, StorageTransaction Tx, PurchaseFiscalReconciliation Row, FinancialDocument Firm)>
        ProducerScenarioAsync()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);
        return (s, tx, row, firm);
    }

    [Fact]
    public async Task Producer_with_authorized_counter_note_moves_the_link_to_the_counter_note_line()
    {
        var (s, tx, row, firm) = await ProducerScenarioAsync();
        var (_, noteLine) = await s.Seed.AddCounterNoteAsync(s.Invoice, s.Line, InvoiceStatus.Confirmed, NfeStatus.Authorized);

        Assert.Equal(1, await Conversion(s, producer: true).ExecuteAsync());

        var link = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Equal((row.Key, noteLine.Key, s.Seed.Contract1.Key, (Guid?)tx.Key, FiscalCoverageStatus.Active, 10_000m, 20_000m),
            (link.Key, link.PurchaseInvoiceItemKey, link.PurchaseContractKey, link.StorageTransactionKey, link.Status,
                link.Quantity, link.Amount));
        // O firme continua o do documento do produtor, com o mesmo valor: intocado.
        var kept = Assert.Single(Firms(s.Seed));
        Assert.Equal((firm.Key, 20_000m, s.Invoice.Key, firm.UpdatedAt), (kept.Key, kept.NetAmount, kept.PurchaseInvoiceKey, kept.UpdatedAt));
    }

    [Fact]
    public async Task Producer_with_counter_note_not_yet_authorized_gives_a_pending_link()
    {
        var (s, _, _, _) = await ProducerScenarioAsync();
        var (_, noteLine) = await s.Seed.AddCounterNoteAsync(s.Invoice, s.Line, InvoiceStatus.Pending, NfeStatus.None);

        Assert.Equal(1, await Conversion(s, producer: true).ExecuteAsync());

        var link = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Equal((noteLine.Key, FiscalCoverageStatus.Pending), (link.PurchaseInvoiceItemKey, link.Status));
    }

    [Fact]
    public async Task Producer_without_counter_note_becomes_a_plan_with_the_same_key_and_the_firm_is_cancelled()
    {
        var (s, tx, row, firm) = await ProducerScenarioAsync();

        Assert.Equal(1, await Conversion(s, producer: true).ExecuteAsync());

        Assert.Empty(await s.Seed.ReadLinksAsync());
        var plan = Assert.Single(await ReadPlansAsync(s.Seed));
        Assert.Equal((row.Key, s.Line.Key!.Value, s.Seed.Contract1.Key, (Guid?)tx.Key, 10_000m, 20_000m, OldCreatedAt, "ana"),
            (plan.Key, plan.PurchaseInvoiceItemKey, plan.PurchaseContractKey, plan.StorageTransactionKey, plan.Quantity,
                plan.Amount, plan.CreatedAt, plan.CreatedBy));
        var cancelled = Assert.Single(Firms(s.Seed));
        Assert.Equal((firm.Key, FinancialDocumentStatus.Canceled), (cancelled.Key, cancelled.Status));

        // Idempotente também pelo plano.
        await AssertNoCandidatesAsync(s.Seed);
        Assert.Equal(0, await Conversion(s, producer: true).ExecuteAsync());
        Assert.Single(await ReadPlansAsync(s.Seed));
    }

    // ---------- idempotência, chave e lotes ----------

    [Fact]
    public async Task Running_twice_converts_once()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        await OldFirmAsync(s, row);

        Assert.Equal(1, await Conversion(s).ExecuteAsync());
        // A marca ConvertedAt (gravada com o vínculo) tira a linha antiga das candidatas.
        await AssertNoCandidatesAsync(s.Seed);
        var logger = new TestLogger<PurchaseCoverageConversionService>();
        Assert.Equal(0, await Conversion(s, logger: logger).ExecuteAsync());

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Single(Firms(s.Seed));
    }

    private static async Task AssertNoCandidatesAsync(PurchaseCoverageSeed seed)
    {
        await using var fresh = seed.FreshContext();
        Assert.Empty(await PurchaseCoverageConversionService.Candidates(fresh, 0).ToListAsync());
    }

    // ---------- revisão final I2: idempotência pela marca da linha antiga ----------

    private static async Task<DateTime?> ConvertedAtAsync(PurchaseCoverageSeed seed, Guid key)
    {
        await using var fresh = seed.FreshContext();
        return (await fresh.PurchaseFiscalReconciliations.AsNoTracking().SingleAsync(r => r.Key == key)).ConvertedAt;
    }

    [Fact]
    public async Task Conversion_marks_the_old_row_as_converted()
    {
        var s = await ScenarioAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var unconvertible = await OldRowAsync(s.Seed, s.Line, await s.Seed.AddTransactionAsync(null, 100m), 100m);
        s.Line.PurchaseContractKey = null;
        await s.Seed.Db.SaveChangesAsync();

        Assert.Equal(1, await Conversion(s).ExecuteAsync());

        Assert.NotNull(await ConvertedAtAsync(s.Seed, row.Key));
        Assert.Null(await ConvertedAtAsync(s.Seed, unconvertible.Key));
    }

    /// <summary>
    /// Cenário do revisor: a linha antiga virou plano, o plano virou vínculo da contra-nota (chave NOVA) e o plano sumiu.
    /// Na gravação seguinte da configuração a linha antiga não pode voltar a ser candidata: daria um segundo vínculo (e um
    /// segundo firme ao autorizar) com a chave antiga.
    /// </summary>
    [Fact]
    public async Task Plan_transferred_to_the_counter_note_is_not_converted_again()
    {
        var (s, _, _, _) = await ProducerScenarioAsync();
        Assert.Equal(1, await Conversion(s, producer: true).ExecuteAsync());
        var (_, noteLine) = await s.Seed.AddCounterNoteAsync(s.Invoice, s.Line, InvoiceStatus.Pending, NfeStatus.None);
        var producer = await s.Seed.Db.Context.PurchaseInvoices.AsNoTracking().Include(i => i.Items)
            .SingleAsync(i => i.Key == s.Invoice.Key);
        s.Seed.Db.Context.ChangeTracker.Clear();
        await PurchaseCoveragePlanTransfer.EnqueueAsync(s.Seed.Db.Context, producer, [noteLine], "carla", s.Seed.Settings);
        await s.Seed.Db.SaveChangesAsync();
        var transferred = Assert.Single(await s.Seed.ReadLinksAsync());
        Assert.Empty(await ReadPlansAsync(s.Seed));

        Assert.Equal(0, await Conversion(s, producer: true).ExecuteAsync());

        Assert.Equal(transferred.Key, Assert.Single(await s.Seed.ReadLinksAsync()).Key);
        Assert.Empty(await ReadPlansAsync(s.Seed));
        Assert.Single(Firms(s.Seed));
    }

    /// <summary>Cenário do revisor: o usuário remove o plano convertido; a gravação seguinte não pode recriá-lo.</summary>
    [Fact]
    public async Task Removed_converted_plan_is_not_recreated()
    {
        var (s, _, _, _) = await ProducerScenarioAsync();
        Assert.Equal(1, await Conversion(s, producer: true).ExecuteAsync());
        var plan = Assert.Single(await ReadPlansAsync(s.Seed));
        s.Seed.Db.Context.ChangeTracker.Clear();
        s.Seed.Db.Context.PurchaseCoveragePlans.Remove(plan);
        await s.Seed.Db.SaveChangesAsync();

        Assert.Equal(0, await Conversion(s, producer: true).ExecuteAsync());

        Assert.Empty(await ReadPlansAsync(s.Seed));
        Assert.Empty(await s.Seed.ReadLinksAsync());
    }

    [Fact]
    public void Candidates_filter_by_the_converted_marker_in_sql_server()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=x;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var ctx = new AppDbContext(options);

        var sql = PurchaseCoverageConversionService.Candidates(ctx, 50).ToQueryString();

        Assert.Contains("[ConvertedAt] IS NULL", sql, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- revisão final I3: resumo do que ficou sem converter ----------

    [Fact]
    public async Task Run_ends_with_one_summary_line_of_the_unconverted_rows_by_reason()
    {
        var s = await ScenarioAsync(lineContract: false);
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        for (var i = 0; i < 2; i++)
            await OldRowAsync(s.Seed, s.Line, await s.Seed.AddTransactionAsync(null, 100m), 100m);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(1, await Conversion(s, logger: logger).ExecuteAsync());

        // Os avisos por linha continuam; o resumo é uma linha só, no fim.
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning));
        var summary = Assert.Single(logger.Entries, e => e.Message.Contains("ficaram sem converter"));
        Assert.Equal(logger.Entries[^1], summary);
        Assert.Contains("2 linha(s) da conciliação antiga ficaram sem converter", summary.Message);
        Assert.Contains("sem contrato: 2", summary.Message);
    }

    // ---------- teto da linha e trava do documento ----------

    [Fact]
    public async Task Old_row_on_a_line_already_filled_by_a_manual_link_stays_unconverted_and_is_logged()
    {
        var s = await ScenarioAsync();
        await s.Seed.AddLinkAsync(s.Line, s.Seed.Contract1, 30_000m, 60_000m);
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(0, await Conversion(s, logger: logger).ExecuteAsync());

        Assert.Single(await s.Seed.ReadLinksAsync());
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"NF {Document(s.Invoice)}", entry.Message);
        Assert.Contains($"romaneio {tx.Code}", entry.Message);
        Assert.Contains("10.000,000 kg", entry.Message);
    }

    /// <summary>
    /// Linha de 3.000 kg = R$ 2.000,00; três linhas antigas de 1.000 kg dariam R$ 666,67 cada (R$ 2.000,01): a última
    /// leva só o que resta, e a soma fecha no total da linha.
    /// </summary>
    [Fact]
    public async Task Rows_that_fill_the_line_never_pass_the_line_total_by_rounding()
    {
        var s = await ScenarioAsync(lineContract: false);
        s.Line.Quantity = 3_000m;
        s.Line.UnitPrice = 0.6666667m;
        await s.Seed.Db.SaveChangesAsync();
        Assert.Equal(2_000m, s.Line.Total);
        for (var i = 0; i < 3; i++)
            await OldRowAsync(s.Seed, s.Line, await s.Seed.AddTransactionAsync(s.Seed.Contract1, 1_000m), 1_000m);

        Assert.Equal(3, await Conversion(s).ExecuteAsync());

        var links = await s.Seed.ReadLinksAsync();
        Assert.Equal(3, links.Count);
        Assert.Equal(3_000m, links.Sum(l => l.Quantity));
        Assert.Equal(2_000m, links.Sum(l => l.Amount));
    }

    [Fact]
    public async Task Busy_document_leaves_its_rows_unconverted_and_the_other_documents_convert()
    {
        var s = await ScenarioAsync();
        var (busyInvoice, busyLine) = await s.Seed.AddThirdPartyInvoiceAsync();
        busyLine.UsageCode = UsageCode;
        busyLine.PurchaseContractKey = s.Seed.Contract1.Key;
        await s.Seed.Db.SaveChangesAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var busyTx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, busyLine, busyTx, 10_000m);
        var reservation = new FakeNfeNumberReservationService { NonReentrant = true };
        reservation.BusyKeys.Add(busyInvoice.Key);
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(1, await Conversion(s, logger: logger, reservation: reservation).ExecuteAsync());

        Assert.Equal(row.Key, Assert.Single(await s.Seed.ReadLinksAsync()).Key);
        Assert.Contains(busyInvoice.Key, reservation.LockedKeys);
        Assert.Contains(s.Invoice.Key, reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains($"NF {Document(busyInvoice)}", entry.Message);
        Assert.Contains($"romaneio {busyTx.Code}", entry.Message);
    }

    [Fact]
    public async Task Producer_row_locks_the_counter_note_that_carries_the_coverage()
    {
        var (s, _, _, _) = await ProducerScenarioAsync();
        var (note, _) = await s.Seed.AddCounterNoteAsync(s.Invoice, s.Line, InvoiceStatus.Confirmed, NfeStatus.Authorized);
        var reservation = new FakeNfeNumberReservationService { NonReentrant = true };

        Assert.Equal(1, await Conversion(s, producer: true, reservation: reservation).ExecuteAsync());

        Assert.Equal([note.Key], reservation.LockedKeys);
        Assert.Equal(0, reservation.LocksHeld);
    }

    [Theory]
    [InlineData("SAPB1", false)]
    [InlineData("STANDALONE", true)]
    public async Task Switch_off_converts_nothing(string erp, bool purchaseEnabled)
    {
        var s = await ScenarioAsync();
        (await s.Seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = purchaseEnabled;
        await s.Seed.Db.SaveChangesAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);

        Assert.Equal(0, await Conversion(s, erp: erp).ExecuteAsync());

        Assert.Empty(await s.Seed.ReadLinksAsync());
        Assert.Empty(await ReadPlansAsync(s.Seed));
        var kept = Assert.Single(Firms(s.Seed));
        Assert.Equal((firm.Key, 20_000m, FinancialDocumentStatus.Open), (kept.Key, kept.NetAmount, kept.Status));
    }

    /// <summary>
    /// O firme composto que precisaria mudar de valor recusa: aquela linha antiga fica sem converter (log com NF e romaneio)
    /// e as outras do mesmo lote seguem, refeitas uma a uma.
    /// </summary>
    [Fact]
    public async Task Composed_firm_that_would_change_leaves_its_row_unconverted_and_the_batch_goes_on()
    {
        var s = await ScenarioAsync();
        var healthyTx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 5_000m);
        var healthy = await OldRowAsync(s.Seed, s.Line, healthyTx, 5_000m);
        await OldFirmAsync(s, healthy);
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var firm = await OldFirmAsync(s, row);
        // Rateado depois que o firme nasceu, e o firme já composto num provisório.
        s.Line.PurchaseContractKey = null;
        (await s.Seed.Db.Context.PurchaseContractsAllocations.SingleAsync(a => a.StorageTransactionKey == tx.Key)).Volume = 6_000m;
        s.Seed.Db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
            { Key = Guid.NewGuid(), PurchaseContractKey = s.Seed.Contract2.Key, StorageTransactionKey = tx.Key, Volume = 4_000m });
        var provisional = new FinancialDocument
        {
            Key = Guid.NewGuid(), Code = "FN-PROV-1", CardCode = PurchaseCoverageSeed.Supplier,
            Direction = FinancialDirection.Payable, Nature = FinancialDocumentNature.Provisional,
            Status = FinancialDocumentStatus.Open, DueDate = new DateTime(2026, 12, 31), NetAmount = 100_000m,
            OriginType = FinancialDocumentOrigin.PurchaseContractPriceFixation, OriginKey = Guid.NewGuid(),
            OriginDocNumber = s.Seed.Contract1.Code, PurchaseContractKey = s.Seed.Contract1.Key, BranchCode = "01",
            Currency = CurrencyType.Brl,
        };
        s.Seed.Db.Context.FinancialDocuments.Add(provisional);
        s.Seed.Db.Context.FinancialDocumentCompositions.Add(new FinancialDocumentComposition
            { Key = Guid.NewGuid(), ProvisionalDocumentKey = provisional.Key, ComposedDocumentKey = firm.Key, Amount = firm.NetAmount });
        await s.Seed.Db.SaveChangesAsync();
        var logger = new TestLogger<PurchaseCoverageConversionService>();

        Assert.Equal(1, await Conversion(s, logger: logger).ExecuteAsync());

        Assert.Equal(healthy.Key, Assert.Single(await s.Seed.ReadLinksAsync()).Key);
        var untouched = Assert.Single(Firms(s.Seed), f => f.OriginKey == row.Key);
        Assert.Equal((20_000m, FinancialDocumentStatus.Open), (untouched.NetAmount, untouched.Status));
        Assert.Equal(2, Firms(s.Seed).Count);
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains($"NF {Document(s.Invoice)}", entry.Message);
        Assert.Contains($"romaneio {tx.Code}", entry.Message);
        Assert.Contains("já está composto", entry.Message);
    }

    /// <summary>Mais de um lote, com linha que não converte no começo da ordem: a paginação passa por ela e não repete.</summary>
    [Fact]
    public async Task Pages_through_more_than_one_batch_past_unconvertible_rows()
    {
        var s = await ScenarioAsync(lineContract: false);
        var total = PurchaseCoverageConversionService.BatchSize + 5;
        for (var i = 0; i < total; i++)
            await OldRowAsync(s.Seed, s.Line, await s.Seed.AddTransactionAsync(s.Seed.Contract1, 100m), 100m);
        for (var i = 0; i < 3; i++)
            await OldRowAsync(s.Seed, s.Line, await s.Seed.AddTransactionAsync(null, 100m), 100m);

        Assert.Equal(total, await Conversion(s).ExecuteAsync());

        Assert.Equal(total, (await s.Seed.ReadLinksAsync()).Count);
        Assert.Equal(0, await Conversion(s).ExecuteAsync());
    }

    [Fact]
    public void Candidates_translate_to_sql_server()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=x;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var ctx = new AppDbContext(options);

        var sql = PurchaseCoverageConversionService.Candidates(ctx, 50).ToQueryString();

        Assert.Contains("FISCAL_COVERAGE_LINKS", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PURCHASE_COVERAGE_PLANS", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", sql, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- gravação da configuração ----------

    private static SapIntegrationSettingsModel PurchaseOn() => new()
    {
        InvoiceSyncIntervalMinutes = 15,
        FiscalCoverageEnabled = true,
        FiscalCoverageStartDate = PurchaseCoverageSeed.StartDate,
        PurchaseCoverageEnabled = true,
        PurchaseCoverageStartDate = PurchaseCoverageSeed.StartDate,
    };

    [Fact]
    public async Task Saving_the_settings_with_the_switch_on_runs_the_conversion()
    {
        var s = await ScenarioAsync();
        (await s.Seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await s.Seed.Db.SaveChangesAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        var row = await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        var conversion = Conversion(s);

        var saved = await new SapIntegrationSettingsService(s.Seed.Db, conversion: conversion,
            configuration: TestConfiguration.With(("ConnectionStrings:SapFiscalAddonDB", "Server=fake;Database=fake"))).SaveAsync(PurchaseOn());

        Assert.True(saved.PurchaseCoverageEnabled);
        Assert.Equal(row.Key, Assert.Single(await s.Seed.ReadLinksAsync()).Key);
    }

    [Fact]
    public async Task Conversion_failure_does_not_undo_the_settings_save_and_goes_to_the_log()
    {
        var s = await ScenarioAsync();
        (await s.Seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await s.Seed.Db.SaveChangesAsync();
        var tx = await s.Seed.AddTransactionAsync(s.Seed.Contract1, 10_000m);
        await OldRowAsync(s.Seed, s.Line, tx, 10_000m);
        // Conversão sobre um contexto descartado: estoura já na leitura da configuração.
        var broken = s.Seed.FreshContext();
        await broken.DisposeAsync();
        var conversion = new PurchaseCoverageConversionService(broken, TestConfiguration.Erp("SAPB1"),
            new FakeNfeNumberReservationService(), new PurchaseCoverageCarrierResolver(s.Seed.Db), FinancialDocumentTestServices.FirmSync(s.Seed.Db, s.Numbers, "SAPB1"));
        var logger = new TestLogger<SapIntegrationSettingsService>();

        var saved = await new SapIntegrationSettingsService(s.Seed.Db, logger, conversion: conversion,
            configuration: TestConfiguration.With(("ConnectionStrings:SapFiscalAddonDB", "Server=fake;Database=fake"))).SaveAsync(PurchaseOn());

        Assert.True(saved.PurchaseCoverageEnabled);
        await using (var fresh = s.Seed.FreshContext())
            Assert.True((await fresh.SapIntegrationSettings.AsNoTracking().SingleAsync()).PurchaseCoverageEnabled);
        Assert.Empty(await s.Seed.ReadLinksAsync());
        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(
            "Cobertura fiscal de compra ligada, mas a conversão da conciliação falhou; grave a configuração de novo para tentar outra vez.",
            entry.Message);
    }

    // ---------- revisão final: dependência que falta não degrada em silêncio ----------

    [Fact]
    public async Task Saving_the_switch_on_in_sapb1_without_the_conversion_fails_loudly_and_saves_nothing()
    {
        var s = await ScenarioAsync();
        (await s.Seed.Db.Context.SapIntegrationSettings.SingleAsync()).PurchaseCoverageEnabled = false;
        await s.Seed.Db.SaveChangesAsync();
        s.Seed.Db.Context.ChangeTracker.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SapIntegrationSettingsService(s.Seed.Db, configuration: TestConfiguration.With(("Erp", "SAPB1"),
                ("ConnectionStrings:SapFiscalAddonDB", "Server=fake;Database=fake"))).SaveAsync(PurchaseOn()));

        await using var fresh = s.Seed.FreshContext();
        Assert.False((await fresh.SapIntegrationSettings.AsNoTracking().SingleAsync()).PurchaseCoverageEnabled);
    }
}
