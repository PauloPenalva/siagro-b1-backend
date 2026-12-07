using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Dtos.Nfe;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// A porta do "Emitir NF-e" do Documento de Entrada em SAPB1 (GAC-1226 fatia 5, spec §6.2): devolução de compra
/// acompanhada → <see cref="SapPurchaseReturnIssueService"/>; o resto → <see cref="SapCounterNoteIssueService"/>, que
/// emite a contra-nota e recusa os demais com <see cref="SapCounterNoteIssueService.OnlyCounterNoteMessage"/>.
/// </summary>
public class SapPurchaseInvoiceNfeIssuerDispatcher(SapCounterNoteIssueService counterNote,
    SapPurchaseReturnIssueService purchaseReturn) : IPurchaseInvoiceNfeIssuer
{
    public bool RequiresSeries => false;

    public async Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series) =>
        await purchaseReturn.AppliesToAsync(key)
            ? await purchaseReturn.IssueAsync(key, userName, series)
            : await counterNote.IssueAsync(key, userName, series);
}
