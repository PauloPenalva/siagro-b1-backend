using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Context;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 4 (spec §6.1): o Terceiro de produtor rural na filial que emite contra-nota confirma só no Siagro; tudo
/// fora disso continua lançando no SAP pela fatia 3.
/// </summary>
public class SapRuralProducerNoteRuleTests
{
    /// <summary>Filial 01 e SAP configurados: marca, grupos e grupo do parceiro no OCRD (nulo = parceiro sem grupo).</summary>
    internal static async Task ConfigureAsync(PurchaseInvoiceSapScenario s, bool counterNote = true, string? groups = "112,113,114",
        short? partnerGroup = 113, bool nfeSequence = true)
    {
        var context = s.Db.Context;
        var branch = await context.Branchs.SingleAsync(b => b.Code == "01");
        branch.IssuesProducerCounterNote = counterNote;
        branch.SapNfSequenceCode = nfeSequence ? 44 : null;
        var settings = await context.SapIntegrationSettings.FirstOrDefaultAsync();
        if (settings is null)
            context.SapIntegrationSettings.Add(new SapIntegrationSettings { RuralProducerGroupCodes = groups });
        else
            settings.RuralProducerGroupCodes = groups;
        await s.Db.SaveChangesAsync();
        context.ChangeTracker.Clear();

        SetPartnerGroup(s, partnerGroup);
        await s.SapDb.SaveChangesAsync();
    }

    internal static void SetPartnerGroup(PurchaseInvoiceSapScenario s, short? group)
    {
        var partner = s.SapDb.BusinessPartners.FirstOrDefault(p => p.CardCode == PurchaseNfeTestSeed.Supplier);
        if (partner is null)
            s.SapDb.BusinessPartners.Add(new Domain.Entities.SAP.BusinessPartner
            {
                CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE", GroupCode = group,
            });
        else
            partner.GroupCode = group;
    }

    internal static SapRuralProducerNoteRule Rule(PurchaseInvoiceSapScenario s, SapPurchaseInvoiceReader? reader = null) =>
        new(s.Counting, TaxTestServices.IssuanceGate(s.Db, s.Erp), reader ?? new SapPurchaseInvoiceReader(s.SapDb),
            NullLogger<SapRuralProducerNoteRule>.Instance);

    [Fact]
    public async Task Rural_producer_in_counter_note_branch_confirms_without_sap()
    {
        var s = await CreateAsync();
        await ConfigureAsync(s);

        await s.ConfirmAsync(s.Service(rural: Rule(s)));

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Equal(0, s.Counting.Begins);
    }

    /// <summary>Anti-objetivo: nada muda fora do alcance — cada linha cria o esboço e lança no SAP como antes.</summary>
    [Theory]
    [InlineData("branch without the counter-note flag", false, "112,113,114", 113, true)]
    [InlineData("no configured groups", true, "", 113, true)]
    [InlineData("partner in a non-producer group", true, "112,113,114", 110, true)]
    [InlineData("partner without a group in the SAP", true, "112,113,114", null, true)]
    [InlineData("flag on but the branch does not issue NF-e", true, "112,113,114", 113, false)]
    public async Task Outside_the_rule_the_note_is_still_posted_to_sap(string case_, bool counterNote, string groups,
        int? partnerGroup, bool nfeSequence)
    {
        var s = await CreateAsync();
        await ConfigureAsync(s, counterNote, groups, (short?)partnerGroup, nfeSequence);

        await s.ConfirmAsync(s.Service(rural: Rule(s)));

        var saved = await s.LoadAsync();
        Assert.True(saved.SapDocEntry == DocEntry, case_);
        Assert.Equal(1, s.Sap.CreateAttempts);
    }

    [Fact]
    public async Task Without_the_counter_note_flag_or_groups_the_sap_is_not_read()
    {
        var s = await CreateAsync();
        await ConfigureAsync(s, counterNote: false);
        var reader = new CountingGroupReader(s.SapDb);

        Assert.False(await Rule(s, reader).StaysInSiagroAsync(await s.LoadAsync()));
        await ConfigureAsync(s, counterNote: true, groups: null);
        Assert.False(await Rule(s, reader).StaysInSiagroAsync(await s.LoadAsync()));

        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task Counter_note_flag_with_the_nfe_gate_inactive_posts_through_slice_3()
    {
        var s = await CreateAsync();
        await ConfigureAsync(s, nfeSequence: false);
        var reader = new CountingGroupReader(s.SapDb);

        Assert.False(await Rule(s, reader).StaysInSiagroAsync(await s.LoadAsync()));

        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task Sap_read_failure_refuses_the_confirmation_and_creates_nothing()
    {
        var s = await CreateAsync();
        await ConfigureAsync(s);
        var reader = new CountingGroupReader(s.SapDb) { FailWith = new TimeoutException("SapDB sem resposta") };

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync(s.Service(rural: Rule(s, reader))));

        Assert.Equal(SapSalesInvoiceDraftService.SapReadFailedMessage, e.Message);
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Equal(InvoiceStatus.Pending, (await s.LoadAsync()).InvoiceStatus);
    }

    [Fact]
    public async Task Rule_never_applies_in_standalone()
    {
        var s = await CreateAsync();
        await ConfigureAsync(s);
        s.Erp = "STANDALONE";

        Assert.False(await Rule(s).StaysInSiagroAsync(await s.LoadAsync()));
    }

    private sealed class CountingGroupReader(SapErpDbContext sap) : SapPurchaseInvoiceReader(sap)
    {
        public int Reads { get; private set; }
        public Exception? FailWith { get; set; }

        public override Task<short?> PartnerGroupAsync(string cardCode, CancellationToken ct = default)
        {
            Reads++;
            return FailWith is not null ? throw FailWith : base.PartnerGroupAsync(cardCode, ct);
        }
    }
}
