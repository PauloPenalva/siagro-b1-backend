using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// GAC-1226 fatia 2 (spec 2026-11-30 §6.1): a devolução de um documento de saída nasce marcada para nota
/// (<see cref="SalesInvoice.IsNfeReturn"/>, nota pendente até ser emitida ou informada)? Uma regra para os dois modos.
/// </summary>
/// <remarks>
/// STANDALONE: a regra só diz se o documento ENTRA no acompanhamento; a NF-e autorizada da origem é conferida depois, na
/// montagem da devolução, com a mensagem de sempre ("transmita a NF-e ou cancele o documento"), porque lá o usuário
/// pode fazer as duas coisas. SAPB1: a NF-e autorizada com chave de 44 dígitos faz parte da regra — a origem emitida
/// pelo Siagro no SAP com a nota Rejeitada (a sincronização a mantém) não pode ser transmitida nem cancelada pelo
/// Siagro, e segue a devolução síncrona sem marca de antes.
/// </remarks>
public class RefusalTaxDocumentRule(TaxCalculationGate taxGate, NfeIssuanceGate issuanceGate)
{
    public const string MixedMessage = "Recuse separadamente os documentos com NF-e e os documentos de outro tipo.";

    /// <summary>Em SAPB1 a nota sai pelo SAP: a natureza vem do SAP e a devolução mantém a da venda.</summary>
    public bool IssuesThroughSap => issuanceGate.IsSapB1;

    /// <summary>
    /// A devolução deste documento nasce marcada para nota? STANDALONE: filial que emite + origem com NF-e (a regra de
    /// sempre da recusa em dois tempos). SAPB1: filial ligada ao envio da nota ao SAP + origem emitida pelo Siagro no
    /// SAP (<see cref="SalesInvoice.SapDraftEntry"/> e <see cref="SalesInvoice.SapDocEntry"/>) com NF-e autorizada e
    /// chave de 44 dígitos; a venda antiga do SAP, o vínculo manual (nota sem esboço) e a nota não autorizada ficam de
    /// fora.
    /// </summary>
    public async Task<bool> TracksTaxDocumentAsync(SalesInvoice origin)
    {
        if (origin.TaxDocumentKind != TaxDocumentKind.Nfe)
            return false;

        if (!issuanceGate.IsSapB1)
            return await taxGate.IsActiveAsync(origin.BranchCode);

        return origin.SapDraftEntry is not null
               && origin.SapDocEntry is not null
               && origin.NfeStatus == NfeStatus.Authorized
               && origin.ChaveNFe is { Length: 44 }
               && await issuanceGate.IsActiveAsync(origin.BranchCode);
    }
}
