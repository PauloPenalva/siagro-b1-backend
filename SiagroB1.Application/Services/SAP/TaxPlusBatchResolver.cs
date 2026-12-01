using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Domain.Dtos.Sap;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.SAP;

/// <summary>
/// Dados da nota no SAP usados para confirmar a entidade emissora. <c>BranchTaxId</c> é o CNPJ da filial;
/// vazio, o CNPJ sai da chave de acesso (posições 7 a 20). <c>Document</c> é o tipo do documento no SAP (nota de saída
/// ou nota de crédito, GAC-1226 fatia 2): decide o tipo no lote (13 × 14) e a tabela de onde vieram os dados.
/// </summary>
public record TaxPlusInvoiceProbe(int DocEntry, int? BranchId, string? CardCode, string? Serial, string? AccessKey,
    string? BranchTaxId, SapMarketingDocument Document = SapMarketingDocument.Invoice);

/// <summary>
/// Descobre a entidade emissora do TaxPlus de uma nota (uma entidade por filial, achada pelo CNPJ) e monta o
/// lote da nota. Singleton: guarda só o cache filial -> entidade; o cliente da API entra por parâmetro
/// porque é registrado como HttpClient tipado (transitório). Não acessa banco.
/// </summary>
public class TaxPlusBatchResolver(ILogger<TaxPlusBatchResolver>? logger = null)
{
    public const int SalesInvoiceDocType = 13;

    private readonly ILogger _logger = logger ?? NullLogger<TaxPlusBatchResolver>.Instance;

    private readonly ConcurrentDictionary<int, string> _issuerByBranch = new();

    /// <summary>Lote = id da entidade + tipo do documento + DocEntry, sem separador.</summary>
    public static string BatchId(string issuerId, int docType, int docEntry) => $"{issuerId}{docType}{docEntry}";

    /// <summary>
    /// Lote e documento já consultado; <c>null</c> = entidade não confirmada ou nota não encontrada.
    /// Propaga <see cref="TaxPlusApiException"/>.
    /// </summary>
    public async Task<(string BatchId, TaxPlusDocument Document)?> ResolveAsync(ITaxPlusApiClient api,
        TaxPlusInvoiceProbe invoice, CancellationToken ct = default)
    {
        if (invoice.BranchId is int branchId && _issuerByBranch.TryGetValue(branchId, out var cachedIssuer))
        {
            var cached = await TryConfirmAsync(api, cachedIssuer, invoice, ct);
            if (cached != null) return cached;
            // A entidade em cache não confirma mais (cadastro mudou): esquece e procura de novo.
            _issuerByBranch.TryRemove(branchId, out _);
        }

        var taxId = ResolveTaxId(invoice);
        if (taxId == null) return null;

        // Todas as candidatas são sondadas: a lista mistura produção e teste com o mesmo CNPJ, e a primeira que confirma
        // não é necessariamente a única.
        var issuers = await api.GetIssuersAsync(ct);
        var found = new List<(string IssuerId, (string BatchId, TaxPlusDocument Document) Resolved)>();
        foreach (var issuer in issuers.Where(i => OnlyDigits(i.TaxId) == taxId))
        {
            if (await TryConfirmAsync(api, issuer.Id, invoice, ct) is { } confirmed)
                found.Add((issuer.Id, confirmed));
        }

        if (found.Count > 1)
        {
            _logger.LogWarning(
                "TaxPlus: a nota {DocEntry} confirma em mais de uma entidade emissora ({Issuers}); nenhuma é usada.",
                invoice.DocEntry, string.Join(", ", found.Select(f => f.IssuerId)));
            return null;
        }

        if (found.Count == 0) return null;
        if (invoice.BranchId is int id) _issuerByBranch[id] = found[0].IssuerId;
        return found[0].Resolved;
    }

    private static async Task<(string BatchId, TaxPlusDocument Document)?> TryConfirmAsync(ITaxPlusApiClient api,
        string issuerId, TaxPlusInvoiceProbe invoice, CancellationToken ct)
    {
        var batchId = BatchId(issuerId, SapMarketingDocumentInfo.TaxPlusDocType(invoice.Document), invoice.DocEntry);
        var document = await api.GetDocumentAsync(batchId, ct);
        return document != null && Matches(document, invoice) ? (batchId, document) : null;
    }

    private static bool Matches(TaxPlusDocument document, TaxPlusInvoiceProbe invoice)
    {
        if (document.DocEntry != invoice.DocEntry) return false;
        if (!string.Equals(document.CardCode?.Trim(), invoice.CardCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        // Chave conhecida dos dois lados decide sozinha: a cópia de teste repete DocEntry, cliente e número.
        if (IsAccessKey(document.AccessKey) && IsAccessKey(invoice.AccessKey))
            return OnlyDigits(document.AccessKey) == OnlyDigits(invoice.AccessKey);
        return SameNumber(document.Number, invoice.Serial);
    }

    private static bool IsAccessKey(string? value) => OnlyDigits(value).Length == 44;

    private static bool SameNumber(string? a, string? b)
    {
        var left = a?.Trim().TrimStart('0');
        var right = b?.Trim().TrimStart('0');
        return !string.IsNullOrEmpty(left) && left == right;
    }

    private static string? ResolveTaxId(TaxPlusInvoiceProbe invoice)
    {
        var taxId = OnlyDigits(invoice.BranchTaxId);
        if (taxId.Length > 0) return taxId;
        var key = OnlyDigits(invoice.AccessKey);
        return key.Length == 44 ? key.Substring(6, 14) : null;
    }

    private static string OnlyDigits(string? value) =>
        string.IsNullOrEmpty(value) ? "" : new string(value.Where(char.IsDigit).ToArray());
}
