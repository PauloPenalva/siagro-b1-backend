using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Dtos.Sap;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>Textos e prioridade da pendência SAP do documento emitido pelo Siagro (GAC-1226).</summary>
public class SapInvoicePendenciesTests
{
    private static SapDraftKeyMatch Match(params SapDraftKeyInvoice[] live) =>
        new(new SapDocumentResult(live[^1].DocEntry, live[^1].DocEntry, 100m, live[^1].Serial, "1", []), live);

    [Fact]
    public void Duplicate_text_names_the_kept_nf_and_the_ones_to_cancel()
    {
        var reason = SapInvoicePendencies.DuplicateReason(131416, 310027, null,
            Match(new SapDraftKeyInvoice(310026, 198233), new SapDraftKeyInvoice(310027, 198234)));

        Assert.Equal(
            "Há mais de uma nota no SAP para o esboço 131416: o Siagro ficou com a NF 000198234; cancele no SAP a(s) outra(s): NF 000198233.",
            reason);
        Assert.True(SapInvoicePendencies.IsDuplicateInvoices(reason));
    }

    [Fact]
    public void Invoice_without_serial_is_named_by_doc_entry()
    {
        var reason = SapInvoicePendencies.DuplicateReason(131416, 310026, null,
            Match(new SapDraftKeyInvoice(310026, null), new SapDraftKeyInvoice(310027, null)));

        Assert.Equal(
            "Há mais de uma nota no SAP para o esboço 131416: o Siagro ficou com a DocEntry 310026; cancele no SAP a(s) outra(s): DocEntry 310027.",
            reason);
    }

    [Fact]
    public void No_duplicate_when_the_adopted_is_the_only_live_one_or_is_not_live()
    {
        Assert.Null(SapInvoicePendencies.DuplicateReason(1, 10, null, Match(new SapDraftKeyInvoice(10, 1))));
        Assert.Null(SapInvoicePendencies.DuplicateReason(1, 10, null, Match(new SapDraftKeyInvoice(11, 1))));
        Assert.Null(SapInvoicePendencies.DuplicateReason(1, 10, null, null));
    }

    [Fact]
    public void Priority_is_duplicate_then_refusal_then_total_then_invone_only()
    {
        var duplicate = SapInvoicePendencies.DuplicateInvoicesMessage(1, "NF 000000001", ["NF 000000002"]);
        var adoptedCancelled = SapInvoicePendencies.AdoptedCancelledWithSiblingMessage("NF 000000001", ["NF 000000002"]);
        const string refusal = "Existe devolução pendente para este documento.";
        var total = SapSalesInvoiceIssueService.TotalMismatchMessage(112m, 100m);
        const string invOne = SapInvoiceSyncService.InvOneOnlyCancelledMessage;

        Assert.True(SapInvoicePendencies.Rank(duplicate) > SapInvoicePendencies.Rank(refusal));
        Assert.Equal(SapInvoicePendencies.Rank(duplicate), SapInvoicePendencies.Rank(adoptedCancelled));
        Assert.True(SapInvoicePendencies.Rank(refusal) > SapInvoicePendencies.Rank(total));
        Assert.True(SapInvoicePendencies.Rank(total) > SapInvoicePendencies.Rank(invOne));

        Assert.False(SapInvoicePendencies.CanReplace(true, duplicate, refusal));
        Assert.False(SapInvoicePendencies.CanReplace(true, refusal, total));
        Assert.False(SapInvoicePendencies.CanReplace(true, total, invOne));
        Assert.True(SapInvoicePendencies.CanReplace(true, refusal, duplicate));
        Assert.True(SapInvoicePendencies.CanReplace(false, duplicate, invOne));
    }

    [Fact]
    public void M7_addon_only_cancelled_text_is_neutral_and_the_old_invone_text_keeps_the_same_rank()
    {
        const string legacy =
            "O InvOne indica a NF-e cancelada, mas a nota não está cancelada no SAP: confira e cancele a nota no SAP.";

        Assert.Equal(
            "O add-on fiscal indica a NF-e cancelada, mas a nota não está cancelada no SAP: confira e cancele a nota no SAP.",
            SapInvoiceSyncService.InvOneOnlyCancelledMessage);
        Assert.Equal(1, SapInvoicePendencies.Rank(SapInvoiceSyncService.InvOneOnlyCancelledMessage));
        Assert.Equal(1, SapInvoicePendencies.Rank(legacy));
        Assert.True(SapInvoiceSyncService.IsAddonOnlyCancelledPendency(legacy));
        Assert.True(SapInvoiceSyncService.IsAddonOnlyCancelledPendency(SapInvoiceSyncService.InvOneOnlyCancelledMessage));
        Assert.False(SapInvoiceSyncService.IsAddonOnlyCancelledPendency("Existe devolução pendente para este documento."));
    }

    [Fact]
    public void Duplicate_family_is_the_duplicate_and_the_adopted_cancelled_texts_only()
    {
        Assert.True(SapInvoicePendencies.IsDuplicateFamily(
            SapInvoicePendencies.DuplicateInvoicesMessage(1, "NF 000000001", ["NF 000000002"])));
        Assert.True(SapInvoicePendencies.IsDuplicateFamily(
            SapInvoicePendencies.AdoptedCancelledWithSiblingMessage("NF 000000001", ["NF 000000002"])));
        Assert.False(SapInvoicePendencies.IsDuplicateFamily("Documento de saída possui retorno."));
        Assert.False(SapInvoicePendencies.IsDuplicateFamily(SapSalesInvoiceIssueService.TotalMismatchMessage(112m, 100m)));
        Assert.False(SapInvoicePendencies.IsDuplicateFamily(null));
    }
}
