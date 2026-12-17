using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Interfaces;

/// <summary>Resposta da consulta na hora: <paramref name="Available"/> = SAP e add-on responderam por todas as notas.</summary>
/// <param name="CancelledNotes">Número (da NF, ou do documento) de cada nota achada cancelada no SAP.</param>
/// <param name="Held">Nota adotada cancelada no SAP com outra nota viva do mesmo esboço: o documento segue vivo, com a
/// pendência gravada. É resposta (não conta em <paramref name="Available"/>); cada fluxo decide se recusa.</param>
public record LiveCheckResult(bool Available, IReadOnlyList<string> CancelledNotes,
    IReadOnlyList<SapNoteCancellation.DeadNote>? Held = null);

/// <summary>
/// Consulta na hora ao SAP e ao add-on fiscal (SEFAZ) antes das ações críticas (GAC-1226 §8): as notas continuam
/// válidas? A nota achada cancelada tem o cancelamento aplicado na hora, em escopo próprio e gravado, mesmo que a ação
/// de quem chama pare. Só existe no SAPB1; quem chama só pergunta com a cobertura fiscal ligada.
/// </summary>
/// <remarks>
/// Quem chama não pode segurar transação, entidade rastreada nem a trava do documento: o cancelamento aplicado aqui
/// leria dado velho ou esperaria pela própria trava. Depois de uma consulta sem problema, quem chama relê o que precisa.
/// </remarks>
public interface IFiscalDocumentLiveCheck
{
    /// <param name="invoiceKeys">Documentos de saída; os sem nota no SAP (<c>SapDocEntry</c>) ficam de fora.</param>
    /// <param name="recentOnly">Todas no SAP; no add-on, só as autorizadas há até 7 dias.</param>
    /// <param name="skipOpenCancellations">Só o "Cancelar" do próprio documento. Fora dele, o documento com cancelamento
    /// pedido pelo Siagro em aberto não é tratado (é da máquina do cancelamento), mas a nota dele já cancelada no SAP deixa
    /// a consulta sem resposta. Com true, ele fica de fora sem ler o SAP: o "Cancelar" retoma e conclui.</param>
    Task<LiveCheckResult> CheckAsync(IReadOnlyCollection<Guid> invoiceKeys, bool recentOnly, CancellationToken ct = default,
        bool skipOpenCancellations = false);

    /// <summary>
    /// Recusa com <see cref="DefaultException"/> quando alguma nota foi achada cancelada (o aviso da nota morta); depois,
    /// com o texto de <paramref name="heldRefusal"/> quando há documento segurado pela outra nota viva do esboço (sem ele,
    /// o segurado não recusa: o "Cancelar" do próprio documento segue como antes); por fim, com
    /// <see cref="FiscalDocumentsUncheckedException"/> quando SAP ou add-on não responderam.
    /// </summary>
    Task EnsureAsync(IReadOnlyCollection<Guid> invoiceKeys, bool recentOnly,
        Func<SapNoteCancellation.DeadNote, string>? heldRefusal = null, CancellationToken ct = default,
        bool skipOpenCancellations = false);
}

/// <summary>A consulta na hora ficou sem resposta do SAP ou do add-on fiscal.</summary>
public class FiscalDocumentsUncheckedException()
    : DefaultException("Não foi possível conferir as notas no SAP e na SEFAZ agora. Tente novamente em instantes.");
