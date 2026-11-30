using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Nota do documento de saída no TaxPlus: documento (nota do SAP + filial + chave) → lote resolvido e documento já
/// consultado. Um lugar só para o XML/DANFE (<see cref="SapSalesInvoiceFiscalFilesService"/>) e para o cancelamento
/// (<see cref="SapSalesInvoiceCancelService"/>). Propaga <see cref="TaxPlusApiException"/>.
/// </summary>
public class TaxPlusSalesInvoiceLocator(ITaxPlusApiClient api, TaxPlusBatchResolver resolver, TaxPlusInvoiceProbeBuilder probes)
{
    /// <summary>
    /// <c>null</c> = nota não localizada: documento sem chave de acesso válida (44 dígitos), entidade não confirmada ou
    /// documento não encontrado. Sem a chave nada é perguntado: o número sozinho confirmaria a cópia de teste da nota.
    /// </summary>
    public async Task<(string BatchId, TaxPlusDocument Document)?> LocateAsync(int docEntry, string? branchCode,
        string? accessKey, CancellationToken ct = default)
    {
        var key = accessKey?.Trim();
        if (key is not { Length: 44 } || !key.All(char.IsAsciiDigit))
            return null;

        var probe = await probes.BuildForSalesInvoiceAsync(docEntry, branchCode, key, ct);
        return await resolver.ResolveAsync(api, probe, ct);
    }
}
