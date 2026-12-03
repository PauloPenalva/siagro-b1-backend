using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Textos e prioridade da pendência do documento de saída emitido pelo Siagro no SAP (<c>SapCancelPending*</c>, GAC-1226).
/// Um documento tem uma pendência só; a regra de quem substitui quem fica aqui, num lugar só, para a sincronização nunca
/// alternar entre dois textos a cada rodada.
/// </summary>
/// <remarks>
/// Prioridade (maior vence; empate substitui, com log): nota duplicada do esboço / nota adotada cancelada com outra viva
/// (4) &gt; recusa de cancelamento e demais textos de negócio (3) &gt; total divergente (2) &gt; cancelada só no InvOne (1).
/// Conferido na base de teste em 27/11/2026: o SAP efetiva de novo um esboço já efetivado e cria outra nota com o mesmo
/// draftKey.
/// </remarks>
public static class SapInvoicePendencies
{
    /// <summary>Começo estável do texto da nota duplicada (o resto varia com as notas).</summary>
    public const string DuplicateInvoicesPrefix = "Há mais de uma nota no SAP para o esboço";

    private const string AdoptedCancelledPrefix = "A nota adotada (";

    /// <summary>Começo do texto do total divergente (<see cref="SapSalesInvoiceIssueService.TotalMismatchMessage"/>).</summary>
    private const string TotalMismatchPrefix = "O total da nota no SAP (";

    /// <summary>"NF 000198233" pelo OINV.Serial (com zeros, como o número do documento); sem Serial, "DocEntry 310026".</summary>
    public static string InvoiceLabel(int docEntry, int? serial) =>
        serial is { } number ? $"NF {SapTaxDocumentFormat.Number(number)}" : $"DocEntry {docEntry}";

    /// <summary>
    /// Mais de uma nota viva do esboço: diz qual o Siagro adotou e quais cancelar — cancelar a adotada faria a
    /// sincronização cancelar o documento com a outra nota viva no SAP.
    /// </summary>
    public static string DuplicateInvoicesMessage(int draftEntry, string keptLabel, IEnumerable<string> otherLabels) =>
        $"{DuplicateInvoicesPrefix} {draftEntry}: o Siagro ficou com a {keptLabel}; cancele no SAP a(s) outra(s): {string.Join(", ", otherLabels)}.";

    /// <summary>A nota adotada foi cancelada no SAP, mas outra do mesmo esboço segue viva: o documento não é cancelado.</summary>
    public static string AdoptedCancelledWithSiblingMessage(string adoptedLabel, IEnumerable<string> otherLabels) =>
        $"{AdoptedCancelledPrefix}{adoptedLabel}) foi cancelada no SAP, mas existe outra nota viva do mesmo esboço ({string.Join(", ", otherLabels)}): confira no SAP qual vale antes de cancelar o documento.";

    public static bool IsDuplicateInvoices(string? reason) =>
        reason is not null && reason.StartsWith(DuplicateInvoicesPrefix, StringComparison.Ordinal);

    /// <summary>Pendência da família da duplicidade: nota duplicada do esboço ou adotada cancelada com outra viva.</summary>
    public static bool IsDuplicateFamily(string? reason) =>
        IsDuplicateInvoices(reason) || (reason is not null && reason.StartsWith(AdoptedCancelledPrefix, StringComparison.Ordinal));

    /// <summary>
    /// Texto da duplicidade para a nota adotada <paramref name="adoptedDocEntry"/>, ou nulo quando ela não é uma de duas
    /// ou mais notas vivas do esboço (adotada cancelada é outro caso: <see cref="AdoptedCancelledWithSiblingMessage"/>).
    /// </summary>
    public static string? DuplicateReason(int draftEntry, int adoptedDocEntry, int? adoptedSerial, SapDraftKeyMatch? match)
    {
        if (match is null)
            return null;

        var adopted = match.LiveInvoices.FirstOrDefault(i => i.DocEntry == adoptedDocEntry);
        var others = match.LiveInvoices.Where(i => i.DocEntry != adoptedDocEntry).ToList();
        if (adopted is null || others.Count == 0)
            return null;

        return DuplicateInvoicesMessage(draftEntry, InvoiceLabel(adoptedDocEntry, adopted.Serial ?? adoptedSerial),
            others.Select(o => InvoiceLabel(o.DocEntry, o.Serial)));
    }

    public static int Rank(string? reason) => reason switch
    {
        null => 0,
        _ when IsDuplicateFamily(reason) => 4,
        SapInvoiceSyncService.InvOneOnlyCancelledMessage or SapInvoiceSyncService.LegacyInvOneOnlyCancelledMessage => 1,
        _ when reason.StartsWith(TotalMismatchPrefix, StringComparison.Ordinal) => 2,
        // Recusa de cancelamento por regra de negócio e os demais textos (inclusive os do esboço).
        _ => 3,
    };

    /// <summary>A pendência <paramref name="next"/> pode entrar no lugar da atual?</summary>
    public static bool CanReplace(bool pending, string? current, string next) =>
        !pending || current is null || current == next || Rank(next) >= Rank(current);

    /// <summary>
    /// Marca a pendência na entidade pela regra de prioridade (quem chama grava). Devolve false quando a atual vence e
    /// fica; substituição de outra pendência vai para o log.
    /// </summary>
    public static bool TrySet(SalesInvoice invoice, string reason, ILogger logger, int maxLength = 500)
    {
        reason = reason.Length > maxLength ? reason[..maxLength] : reason;
        if (!CanReplace(invoice.SapCancelPending, invoice.SapCancelPendingReason, reason))
        {
            logger.LogInformation("Pendência SAP do documento {Key} mantida (\"{Current}\" vence \"{Reason}\").", invoice.Key,
                invoice.SapCancelPendingReason, reason);
            return false;
        }

        if (invoice.SapCancelPending && invoice.SapCancelPendingReason is { } previous && previous != reason)
            logger.LogWarning("Pendência SAP do documento {Key} substituída: \"{Previous}\" → \"{Reason}\".", invoice.Key,
                previous, reason);

        invoice.SapCancelPending = true;
        invoice.SapCancelPendingReason = reason;
        invoice.SapCancelDetectedAt ??= DateTime.Now;
        return true;
    }

    /// <summary>Tira a pendência atual (quem chama decide se é a certa).</summary>
    public static void Clear(SalesInvoice invoice)
    {
        invoice.SapCancelPending = false;
        invoice.SapCancelPendingReason = null;
        invoice.SapCancelDetectedAt = null;
    }
}
