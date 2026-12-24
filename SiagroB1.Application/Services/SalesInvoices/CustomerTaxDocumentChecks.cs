using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// A nota que o CLIENTE emitiu, como digitada: chave de acesso, número, série e data de emissão. A data vale entre
/// <paramref name="EarliestIssueDate"/> (quando há) e hoje, e a recusa diz <paramref name="IssueDateMessage"/>.
/// <paramref name="IgnoreInvoiceKey"/> é o documento que está recebendo a nota: ele não conta como "outro documento".
/// </summary>
public sealed record CustomerTaxDocument(string? CardCode, string? AccessKey, string? Number, string? Series,
    DateTime IssueDate, DateTime? EarliestIssueDate, string IssueDateMessage, Guid? IgnoreInvoiceKey);

/// <summary>Nota conferida, no formato da NF-e própria: número com 9 dígitos e série sem zeros à esquerda.</summary>
public sealed record CheckedCustomerTaxDocument(string AccessKey, string Number, string Series);

/// <summary>
/// Conferência da nota emitida pelo cliente (GAC-1226): a mesma do "Informar Nota Fiscal" da devolução de venda e da
/// devolução do cliente dos ajustes fiscais.
/// </summary>
public class CustomerTaxDocumentChecks(IUnitOfWork db, IBusinessPartnerService partners, TimeProvider? clock = null)
{
    /// <summary>
    /// Ordem: chave (44 dígitos, dígito verificador, modelo 55) → número/série × chave → emitente = CNPJ do cliente →
    /// data entre <see cref="CustomerTaxDocument.EarliestIssueDate"/> e hoje (Brasília) → chave não usada em outra saída
    /// viva nem em entrada viva.
    /// </summary>
    public async Task<CheckedCustomerTaxDocument> EnsureAsync(CustomerTaxDocument document)
    {
        // Espaços e pontos da chave colada da tela do SEFAZ não contam; qualquer outro caractere não é dígito.
        var typed = new string((document.AccessKey ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '.').ToArray());
        if (typed.Length != NfeAccessKey.Length || !typed.All(char.IsAsciiDigit))
            throw new DefaultException(SalesReturnInformTaxDocumentService.KeyLengthMessage);
        var accessKey = typed;
        if (!NfeAccessKey.HasValidCheckDigit(accessKey))
            throw new DefaultException(SalesReturnInformTaxDocumentService.CheckDigitMessage);
        if (NfeAccessKey.Model(accessKey) != "55")
            throw new DefaultException(SalesReturnInformTaxDocumentService.ModelMessage);

        var number = DigitsValue(document.Number, 9, SalesReturnInformTaxDocumentService.NumberLengthMessage);
        var series = DigitsValue(document.Series, 3, SalesReturnInformTaxDocumentService.SeriesLengthMessage);
        if (number != NfeAccessKey.Number(accessKey) || series != NfeAccessKey.Series(accessKey))
            throw new DefaultException(SalesReturnInformTaxDocumentService.NumberSeriesMessage);

        await EnsureIssuerIsCustomerAsync(document.CardCode, accessKey);
        EnsureIssueDate(document);
        await EnsureAccessKeyNotUsedAsync(accessKey, document.IgnoreInvoiceKey);

        // Gravados no formato da NF-e própria (número com 9 dígitos, série sem zeros à esquerda): listas, relatórios e
        // buscas não divergem entre a nota emitida e a informada (revisão final A-M1).
        return new CheckedCustomerTaxDocument(accessKey,
            number.ToString("D9", CultureInfo.InvariantCulture),
            series.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Número/série digitados: só dígitos (senão não conferem com a chave); zeros à esquerda não contam e o que sobra
    /// tem no máximo <paramref name="maxDigits"/> dígitos.
    /// </summary>
    private static int DigitsValue(string? typed, int maxDigits, string tooLongMessage)
    {
        var text = typed?.Trim() ?? string.Empty;
        if (text.Length == 0 || !text.All(char.IsAsciiDigit))
            throw new DefaultException(SalesReturnInformTaxDocumentService.NumberSeriesMessage);

        var significant = text.TrimStart('0');
        if (significant.Length > maxDigits)
            throw new DefaultException(tooLongMessage);
        return significant.Length == 0 ? 0 : int.Parse(significant, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// CNPJ emitente (posições 7-20) igual ao do cliente. O cadastro vem de <see cref="IBusinessPartnerService"/>, que
    /// serve os dois modos (tabela local ou banco do SAP). Sem CNPJ no cadastro (CPF, vazio, estrangeiro): não confere.
    /// </summary>
    private async Task EnsureIssuerIsCustomerAsync(string? cardCode, string accessKey)
    {
        if (string.IsNullOrWhiteSpace(cardCode)) return;

        var partner = await partners.GetByIdAsync(cardCode);
        var taxId = new string((partner?.TaxId ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (taxId.Length != 14) return;

        if (taxId != NfeAccessKey.IssuerTaxId(accessKey))
            throw new DefaultException(SalesReturnInformTaxDocumentService.IssuerMessage);
    }

    /// <summary>Data de emissão entre a data mínima (quando há) e hoje, em Brasília.</summary>
    private void EnsureIssueDate(CustomerTaxDocument document)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var today = TimeZoneInfo.ConvertTime(now, NfeIssueInputAssembler.BrasiliaZone).Date;

        if (document.IssueDate.Date > today
            || (document.EarliestIssueDate is { } earliest && document.IssueDate.Date < earliest.Date))
            throw new DefaultException(document.IssueDateMessage);
    }

    /// <summary>
    /// Número e série da nota do cliente não estão em outro documento vivo do MESMO cliente com nota emitida por ele
    /// (<c>TaxDocumentIssuedByThirdParty</c>). Só a devolução do cliente chama (S-1 da conferência real no SAP de teste: o
    /// SAP aceita a segunda nota de crédito com o mesmo número e outra chave); o "Informar Nota Fiscal" não muda.
    /// <paramref name="document"/> já vem no formato gravado (<see cref="EnsureAsync"/>: número com 9 dígitos, série sem
    /// zeros à esquerda), então zeros à esquerda digitados não escapam e a comparação é exata (busca pelo índice
    /// IX_SALES_INVOICES_TaxDocumentNumber_TaxDocumentSeries_CardCode, sem varrer a tabela dentro da transação). Cancelado não conta: a devolução
    /// cancelada pela sincronização guarda o número.
    /// </summary>
    public async Task EnsureCustomerNumberNotUsedAsync(string cardCode, CheckedCustomerTaxDocument document)
    {
        var number = document.Number;
        var series = document.Series;
        var other = await db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.TaxDocumentNumber == number && i.TaxDocumentSeries == series && i.CardCode == cardCode
                        && i.TaxDocumentIssuedByThirdParty && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .Select(i => new { i.InvoiceNumber }).FirstOrDefaultAsync();
        if (other is not null)
            throw new DefaultException(
                $"Já existe uma nota do cliente com o número {number} e a série {series} registrada no documento " +
                $"{other.InvoiceNumber}. Confira o número informado.");
    }

    /// <summary>
    /// Só a unicidade: a chave (normalizada) não está em outra saída viva nem em entrada viva. Pública para a devolução do
    /// cliente refazê-la dentro da transação, depois da trava da chave (GAC-1226 parte B). <paramref name="ignoreInvoiceKey"/>
    /// é o documento que recebe a nota.
    /// </summary>
    public async Task EnsureAccessKeyNotUsedAsync(string accessKey, Guid? ignoreInvoiceKey = null)
    {
        var sale = await db.Context.SalesInvoices.AsNoTracking()
            .Where(i => i.ChaveNFe == accessKey && (ignoreInvoiceKey == null || i.Key != ignoreInvoiceKey)
                        && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .Select(i => new { i.InvoiceNumber }).FirstOrDefaultAsync();
        if (sale is not null)
            throw new DefaultException($"Esta chave de acesso já está em outro documento ({sale.InvoiceNumber}).");

        var purchase = await db.Context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.ChaveNFe == accessKey && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .Select(i => new { i.InvoiceNumber }).FirstOrDefaultAsync();
        if (purchase is not null)
            throw new DefaultException($"Esta chave de acesso já está em outro documento ({purchase.InvoiceNumber}).");
    }
}
