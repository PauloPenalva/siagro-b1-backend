using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// "Faturar" a carga em SAPB1, filial ligada (GAC-1226 parte B, B9): o documento nasce Confirmado e o esboço da
/// nota nasce no SAP na mesma operação, imediatamente antes do commit. A atomicidade é provada pelo protocolo da
/// transação (o InMemory não desfaz nada) e pelo que foi pedido à Service Layer de mentira.
/// </summary>
public class ShipmentLoadBillingSapDraftTests : IDisposable
{
    private const string Refusal =
        "O SAP recusou: 1320000258 - Select business partner assigned to specified branch '3'";

    private readonly SapDraftBillingScenario _s = new();

    public void Dispose() => _s.Dispose();

    [Fact]
    public async Task Billing_in_a_linked_branch_creates_the_draft_and_stores_its_entry()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);

        await _s.Billing().ExecuteAsync(_s.Invoice(), "tester");

        var saved = await _s.Db.Context.SalesInvoices.AsNoTracking().Include(i => i.Items).SingleAsync();
        Assert.Equal(SapDraftBillingScenario.Total, saved.GrandTotal);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, saved.SapDraftEntry);
        Assert.Equal("5502", saved.Items.Single().Cfop);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(["Begin", "Commit"], _s.Recorder!.Log);

        var draft = Assert.Single(_s.Sap.CreatedDrafts);
        Assert.Equal("01", _s.Load.BranchCode);
        Assert.Equal(1, draft.BPL_IDAssignedToInvoice);
        Assert.Equal("PR", draft.TaxExtension.VehicleState);
        Assert.Contains("CARGA CG000007", draft.Comments);
        Assert.Contains($"DOC {saved.InvoiceNumber}", draft.Comments);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestOperation.CreateDraft, request.Operation);
        Assert.Equal(SapRequestDocumentType.SalesInvoice, request.DocumentType);
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(saved.Key, request.DocumentKey);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, request.SapDraftEntry);
        Assert.Equal("tester", request.CreatedBy);
        Assert.Matches("^[0-9A-F]{12}$", request.Reference);
        Assert.StartsWith($"SIAGRO {request.Reference} ", draft.Comments);
    }

    [Fact]
    public async Task Sap_refusal_fails_billing_and_commits_nothing()
    {
        await _s.SeedAsync();
        _s.Sap.FailCreateWith = new DefaultException(Refusal);
        var invoice = _s.Invoice();

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing().ExecuteAsync(invoice, "tester"));

        // A mensagem do SAP chega intacta ao controller (400 com e.Message).
        Assert.Equal(Refusal, e.Message);
        Assert.Equal(["Begin", "Rollback"], _s.Recorder!.Log);
        Assert.Null(invoice.SapDraftEntry);
        Assert.Empty(_s.Sap.DeletedDrafts);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.Equal(Refusal, request.LastError);
        Assert.Null(request.SapDraftEntry);
    }

    [Fact]
    public async Task Commit_failure_deletes_the_draft()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing(failCommit: true).ExecuteAsync(_s.Invoice(), "tester"));

        Assert.Equal("Falha simulada no commit.", e.Message);
        Assert.Equal([SapDraftBillingScenario.DraftEntry], _s.Sap.DeletedDrafts);
        Assert.Equal(["Begin", "Commit", "Rollback"], _s.Recorder!.Log);

        // Esboço apagado: o pedido deixa de ser candidato da limpeza de órfãos.
        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Failed, request.Status);
        Assert.NotNull(request.LastError);
    }

    [Fact]
    public async Task Compensation_failure_keeps_the_request_for_the_orphan_cleaner()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);
        _s.Sap.FailDeleteWith = new SapResultUnknownException("timeout");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => _s.Billing(failCommit: true).ExecuteAsync(_s.Invoice(), "tester"));

        // O erro que sobe é o do commit; a compensação nunca lança.
        Assert.Equal("Falha simulada no commit.", e.Message);
        Assert.Equal(["Begin", "Commit", "Rollback"], _s.Recorder!.Log);

        var request = Assert.Single(await _s.RequestsAsync());
        Assert.Equal(SapRequestStatus.Succeeded, request.Status);
        Assert.Equal(SapDraftBillingScenario.DraftEntry, request.SapDraftEntry);
        Assert.NotNull(request.LastError);
    }

    [Fact]
    public async Task Unlinked_branch_never_calls_sap()
    {
        await _s.SeedAsync(linkedBranch: false);

        await _s.Billing().ExecuteAsync(_s.Invoice(), "tester");

        var saved = await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.SapDraftEntry);
        Assert.Equal(0, _s.Sap.CreateAttempts);
        Assert.Empty(await _s.RequestsAsync());
    }

    [Fact]
    public async Task Other_kind_document_never_calls_sap()
    {
        await _s.SeedAsync();

        await _s.Billing().ExecuteAsync(_s.Invoice(kind: TaxDocumentKind.Other), "tester");

        var saved = await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.True(saved.WithoutTaxDocument);
        Assert.Null(saved.SapDraftEntry);
        Assert.Equal(0, _s.Sap.CreateAttempts);
        Assert.Empty(await _s.RequestsAsync());
    }

    [Fact]
    public async Task Standalone_never_calls_sap_even_with_the_draft_service_wired()
    {
        // Defesa em profundidade: em STANDALONE o registrado é o nulo, mas o serviço do SAP também recusa.
        await _s.SeedAsync();

        await _s.Billing(erp: "STANDALONE").ExecuteAsync(_s.Invoice(), "tester");

        Assert.Equal(0, _s.Sap.CreateAttempts);
        Assert.Empty(await _s.RequestsAsync());
    }

    [Fact]
    public async Task Invoice_customer_different_from_the_contract_goes_to_sap()
    {
        await _s.SeedAsync();
        _s.Sap.NextDraft = SapDraftBillingScenario.SapDraft(SapDraftBillingScenario.Total);

        await _s.Billing().ExecuteAsync(_s.Invoice(cardCode: "C0002"), "tester");

        Assert.Equal("C0002", Assert.Single(_s.Sap.CreatedDrafts).CardCode);
        var saved = await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("C0002", saved.CardCode);

        // O saldo baixa no contrato da liberação, cujo cliente é outro.
        var allocation = Assert.Single(await _s.Db.Context.SalesContractsAllocations.AsNoTracking().ToListAsync());
        Assert.Equal(_s.Contract.Key, allocation.SalesContractKey);
        var release = await _s.Db.Context.SalesShipmentReleases.AsNoTracking().SingleAsync();
        Assert.Equal(SapDraftBillingScenario.Quantity, release.ShippedQuantity);
    }

    [Fact]
    public async Task Billing_without_the_draft_service_keeps_working()
    {
        await _s.SeedAsync();

        await _s.Billing(withDraft: false).ExecuteAsync(_s.Invoice(), "tester");

        Assert.Null((await _s.Db.Context.SalesInvoices.AsNoTracking().SingleAsync()).SapDraftEntry);
        Assert.Equal(0, _s.Sap.CreateAttempts);
    }
}
