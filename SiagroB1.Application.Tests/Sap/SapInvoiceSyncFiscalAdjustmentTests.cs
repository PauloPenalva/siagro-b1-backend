using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Atualizar situação" do complemento e da devolução fiscal em SAPB1 (GAC-1226 parte A, tarefa 5): a mesma sincronização
/// da venda (nota de saída) e da devolução (nota de crédito) — adota a nota, autoriza, rejeita e segue o cancelamento
/// feito no SAP cancelando o documento no Siagro, sem nenhum efeito em contrato ou carga.
/// </summary>
public class SapInvoiceSyncFiscalAdjustmentTests
{
    public static IEnumerable<object[]> Cases() =>
    [
        [SalesInvoiceType.Complement, false], [SalesInvoiceType.Complement, true],
        [SalesInvoiceType.FiscalReturn, false], [SalesInvoiceType.FiscalReturn, true],
    ];

    private static async Task<SapFiscalAdjustmentScenario> IssuedAsync(SalesInvoiceType type, bool withLoad,
        NfeStatus status = NfeStatus.Processing)
    {
        var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad);
        await s.CreateDraftAsync();
        await s.MarkIssuedAsync(status);
        return s;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Draft_already_converted_in_the_sap_is_adopted(SalesInvoiceType type, bool withLoad)
    {
        using var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad);
        await s.CreateDraftAsync();
        var before = await s.SnapshotAsync();
        s.Sap.DraftStates[s.DraftEntry] = SapDraftState.Closed;
        if (s.IsComplement) s.Sap.InvoiceByReference = s.Note(); else s.Sap.CreditMemoByReference = s.Note();
        await s.AddSapNoteAsync();

        await s.Sync().RefreshOneAsync(s.DocKey);

        var saved = await s.ReloadAsync();
        Assert.Equal(s.NoteEntry, saved.SapDocEntry);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(before, await s.SnapshotAsync());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Authorized_in_the_addon_fills_key_protocol_and_date(SalesInvoiceType type, bool withLoad)
    {
        using var s = await IssuedAsync(type, withLoad);
        var before = await s.SnapshotAsync();
        var fiscal = new SapFiscalAdjustmentScenario.FixedFiscal(s.Authorized());

        var outcome = await s.Sync(fiscal).RefreshOneAsync(s.DocKey);

        var saved = await s.ReloadAsync();
        Assert.Equal(NfeStatus.Authorized, saved.NfeStatus);
        Assert.Equal(NfeStatus.Authorized, outcome.NfeStatus);
        Assert.Equal(SapFiscalAdjustmentScenario.AccessKey, saved.ChaveNFe);
        Assert.Equal("135260000123456", saved.NfeProtocol);
        Assert.Equal(new DateTime(2026, 12, 22, 9, 40, 0), saved.NfeAuthorizedAt);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        // O add-on é perguntado pela tabela do tipo: nota de saída para o complemento, nota de crédito para a devolução.
        if (s.IsComplement)
        {
            Assert.Contains(s.NoteEntry, fiscal.AskedInvoices);
            Assert.Empty(fiscal.AskedCreditMemos);
        }
        else
        {
            Assert.Contains(s.NoteEntry, fiscal.AskedCreditMemos);
            Assert.Empty(fiscal.AskedInvoices);
        }
        Assert.Equal(before, await s.SnapshotAsync());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Rejected_in_the_addon_marks_the_nfe_rejected_and_keeps_the_document(SalesInvoiceType type, bool withLoad)
    {
        using var s = await IssuedAsync(type, withLoad);
        var before = await s.SnapshotAsync();

        await s.Sync(new SapFiscalAdjustmentScenario.FixedFiscal(s.Rejected())).RefreshOneAsync(s.DocKey);

        var saved = await s.ReloadAsync();
        Assert.Equal(NfeStatus.Rejected, saved.NfeStatus);
        Assert.Equal("Rejeição 539: duplicidade de NF-e", saved.NfeStatusReason);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(before, await s.SnapshotAsync());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Rejected_then_authorized_after_the_fiscal_fixes_it_is_followed(SalesInvoiceType type, bool withLoad)
    {
        using var s = await IssuedAsync(type, withLoad, NfeStatus.Rejected);

        await s.Sync(new SapFiscalAdjustmentScenario.FixedFiscal(s.Authorized())).RefreshOneAsync(s.DocKey);

        Assert.Equal(NfeStatus.Authorized, (await s.ReloadAsync()).NfeStatus);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Note_cancelled_in_the_sap_cancels_the_document_with_no_effect_on_contract_or_load(SalesInvoiceType type, bool withLoad)
    {
        using var s = await IssuedAsync(type, withLoad, NfeStatus.Authorized);
        var before = await s.SnapshotAsync();
        await s.SetSapNoteCanceledAsync("Y");

        await s.Sync(new SapFiscalAdjustmentScenario.FixedFiscal(s.Authorized())).RefreshOneAsync(s.DocKey);

        var saved = await s.ReloadAsync();
        Assert.Equal(InvoiceStatus.Cancelled, saved.InvoiceStatus);
        Assert.Equal(NfeStatus.Cancelled, saved.NfeStatus);
        Assert.False(saved.SapCancelPending);
        Assert.Equal(before, await s.SnapshotAsync());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Note_cancelled_in_the_sap_while_processing_also_cancels_the_document(SalesInvoiceType type, bool withLoad)
    {
        using var s = await IssuedAsync(type, withLoad);
        var before = await s.SnapshotAsync();
        await s.SetSapNoteCanceledAsync("Y");

        await s.Sync().RefreshOneAsync(s.DocKey);

        Assert.Equal(InvoiceStatus.Cancelled, (await s.ReloadAsync()).InvoiceStatus);
        Assert.Equal(before, await s.SnapshotAsync());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Note_cancelled_in_the_sap_without_a_nfe_status_cancels_the_document(SalesInvoiceType type, bool withLoad)
    {
        // Nota no SAP mas NF-e ainda sem situação (None): a devolução fiscal sai pelo caminho da nota de crédito
        // (CancelForSapCancelledCreditMemoAsync); o complemento, pelo da nota de saída.
        using var s = await IssuedAsync(type, withLoad, NfeStatus.None);
        var before = await s.SnapshotAsync();
        await s.SetSapNoteCanceledAsync("Y");

        await s.Sync().RefreshOneAsync(s.DocKey);

        Assert.Equal(InvoiceStatus.Cancelled, (await s.ReloadAsync()).InvoiceStatus);
        Assert.Equal(before, await s.SnapshotAsync());
    }
}
