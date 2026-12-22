using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// "Transmitir NF-e" do complemento (nota de saída sem base) e da devolução fiscal (nota de crédito baseada) em SAPB1
/// (GAC-1226 parte A, tarefa 5, spec §6): os mesmos serviços da venda e da devolução, com e sem carga, sem nenhum efeito
/// em contrato ou carga. Esboço criado pelo serviço real; SAP, Service Layer e TaxPlus de mentira.
/// </summary>
public class SapSalesFiscalAdjustmentIssueTests
{
    private const string AlreadyIssued = "A nota fiscal deste documento já existe no SAP.";

    private static async Task<SapFiscalAdjustmentScenario> ReadyAsync(SalesInvoiceType type, bool withLoad, DateTime? date = null)
    {
        var s = await SapFiscalAdjustmentScenario.CreateAsync(type, withLoad, date);
        await s.CreateDraftAsync();
        return s;
    }

    private static async Task<Domain.Dtos.Nfe.NfeIssueOutcomeDto> IssueAsync(SapFiscalAdjustmentScenario s)
    {
        var db = s.Seed.NewDb();
        return await s.IssueService(db).IssueAsync(s.DocKey, "tester", null);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement, false)]
    [InlineData(SalesInvoiceType.Complement, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, false)]
    [InlineData(SalesInvoiceType.FiscalReturn, true)]
    public async Task Transmitting_converts_the_draft_and_stores_number_series_and_processing(SalesInvoiceType type, bool withLoad)
    {
        using var s = await ReadyAsync(type, withLoad);
        var before = await s.SnapshotAsync();
        s.ProgramConvert();

        var outcome = await IssueAsync(s);

        Assert.Equal([s.DraftEntry], s.Sap.ConvertedDrafts);
        var saved = await s.ReloadAsync();
        Assert.Equal(s.NoteEntry, saved.SapDocEntry);
        Assert.Equal(s.DraftEntry, saved.SapDraftEntry);
        Assert.Equal("000198233", saved.TaxDocumentNumber);
        Assert.Equal("001", saved.TaxDocumentSeries);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal("Nota enviada ao SAP. Aguardando autorização.", outcome.Reason);

        var request = Assert.Single(await s.RequestsAsync(SapRequestOperation.ConvertDraft));
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(s.IsComplement ? SapRequestDocumentType.SalesInvoice : SapRequestDocumentType.SalesReturn, request.DocumentType);
        Assert.Equal(s.NoteEntry, request.SapDocEntry);
        // A nota é procurada só na tabela do tipo.
        if (s.IsComplement) Assert.True(s.Sap.InvoiceLookups > 0); else Assert.Equal(0, s.Sap.InvoiceLookups);
        Assert.Equal(0, s.Emission.LocksHeld);
        Assert.Equal(before, await s.SnapshotAsync());
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement, false)]
    [InlineData(SalesInvoiceType.Complement, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, false)]
    [InlineData(SalesInvoiceType.FiscalReturn, true)]
    public async Task Second_transmit_is_refused_without_calling_the_sap(SalesInvoiceType type, bool withLoad)
    {
        using var s = await ReadyAsync(type, withLoad);
        s.ProgramConvert();
        await IssueAsync(s);

        var e = await Assert.ThrowsAsync<DefaultException>(() => IssueAsync(s));

        Assert.Equal(AlreadyIssued, e.Message);
        Assert.Single(s.Sap.ConvertedDrafts);
    }

    [Theory]
    [InlineData(SalesInvoiceType.Complement, false)]
    [InlineData(SalesInvoiceType.Complement, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, false)]
    [InlineData(SalesInvoiceType.FiscalReturn, true)]
    public async Task Unknown_result_is_adopted_by_the_next_transmit_without_converting_again(SalesInvoiceType type, bool withLoad)
    {
        using var s = await ReadyAsync(type, withLoad);
        s.ProgramConvert();
        s.Sap.ConvertThenFailWith = new SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAsync<DefaultException>(() => IssueAsync(s));
        Assert.Equal(SapSalesInvoiceIssueService.UnconfirmedMessage, e.Message);
        Assert.Null((await s.ReloadAsync()).SapDocEntry);

        s.Sap.ConvertThenFailWith = null;
        var outcome = await IssueAsync(s);

        Assert.Single(s.Sap.ConvertedDrafts);
        Assert.Equal(NfeStatus.Processing, outcome.NfeStatus);
        Assert.Equal(s.NoteEntry, (await s.ReloadAsync()).SapDocEntry);
        Assert.Equal(SapRequestStatus.Succeeded, Assert.Single(await s.RequestsAsync(SapRequestOperation.ConvertDraft)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complement_dated_yesterday_is_refused_with_the_date_rule_and_nothing_is_converted(bool withLoad)
    {
        using var s = await ReadyAsync(SalesInvoiceType.Complement, withLoad, SapFiscalAdjustmentScenario.Yesterday);
        s.ProgramConvert();

        var e = await Assert.ThrowsAsync<DefaultException>(() => IssueAsync(s));

        // O documento de ajuste fiscal não é editado nem tem a confirmação estornada (Tarefa 2): mandar "estornar e alterar a
        // data" seria um beco sem saída; o caminho é cancelar e emitir outro.
        Assert.Equal("A data do documento (21/12/2026) precisa ser a de hoje para transmitir a NF-e: " +
                     "documento de ajuste fiscal não é editado nem tem a confirmação estornada, " +
                     "cancele-o e emita outro com a data de hoje.", e.Message);
        Assert.Empty(s.Sap.ConvertedDrafts);
        var saved = await s.ReloadAsync();
        Assert.Null(saved.SapDocEntry);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fiscal_return_dated_yesterday_is_rebased_on_today_and_converted_once(bool withLoad)
    {
        using var s = await ReadyAsync(SalesInvoiceType.FiscalReturn, withLoad, SapFiscalAdjustmentScenario.Yesterday);
        s.ProgramConvert();
        var before = await s.SnapshotAsync();

        await IssueAsync(s);

        Assert.Equal([SapFiscalAdjustmentScenario.CreditMemoDraftEntry], s.Sap.DeletedDrafts);
        Assert.Equal(2, s.Sap.CreatedDrafts.Count);
        var rebased = s.Sap.CreatedDrafts[1];
        Assert.Equal("oCreditNotes", rebased.DocObjectCode);
        Assert.Equal("2026-12-22", rebased.DocDate);
        Assert.Equal("2026-12-22", rebased.TaxDate);
        Assert.Equal([SapFiscalAdjustmentScenario.CreditMemoDraftEntry + 1], s.Sap.ConvertedDrafts);
        var saved = await s.ReloadAsync();
        Assert.Equal(s.NoteEntry, saved.SapDocEntry);
        Assert.Equal(SapFiscalAdjustmentScenario.CreditMemoDraftEntry + 1, saved.SapDraftEntry);
        Assert.Equal(NfeStatus.Processing, saved.NfeStatus);
        Assert.Equal(SapFiscalAdjustmentScenario.Yesterday, saved.InvoiceDate);
        Assert.Equal(before, await s.SnapshotAsync());
    }
}
