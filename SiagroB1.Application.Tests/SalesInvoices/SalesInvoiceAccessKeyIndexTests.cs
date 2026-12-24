using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// GAC-1226 parte B (I-1): a conferência de chave já usada (<c>CustomerTaxDocumentChecks.EnsureAccessKeyNotUsedAsync</c>)
/// busca <c>SALES_INVOICES</c> pela chave da NF-e. Sem índice, a busca varria a tabela e esperava atrás da linha ainda não
/// gravada de outra devolução enquanto o SAP respondia. O índice NÃO é único: bancos antigos guardam chaves repetidas e a
/// migration falharia no deploy. Filtrado só por <c>IS NOT NULL</c> (metade das linhas não tem chave): o SQL Server usa o
/// índice filtrado com a chave parametrizada (plano real medido na cópia). Nada de status no filtro — a consulta aceita
/// <c>InvoiceStatus IS NULL</c> e o SQL Server não casaria. O InMemory não aplica índice: o modelo do EF é lido diretamente.
/// </summary>
public class SalesInvoiceAccessKeyIndexTests
{
    [Fact]
    public void Sales_invoice_has_a_non_unique_index_on_the_access_key_filtered_only_by_not_null()
    {
        var index = Assert.Single(
            TestDb.CreateUnitOfWork().Context.Model.FindEntityType(typeof(SalesInvoice))!.GetIndexes(),
            i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SalesInvoice.ChaveNFe)]));

        Assert.False(index.IsUnique);
        Assert.Equal("[ChaveNFe] IS NOT NULL", index.GetFilter());
    }

    /// <summary>
    /// Na mesma transação, a criação confere se o número gerado está livre (<c>AnyAsync(InvoiceNumber == c)</c>). Sem índice
    /// essa conferência também varria a tabela e parava na linha não gravada da outra devolução — corrigir só a chave
    /// deixava a fila no lugar. Não é único pelo mesmo motivo (números repetidos em bancos antigos).
    /// </summary>
    [Fact]
    public void Sales_invoice_has_a_non_unique_unfiltered_index_on_the_invoice_number()
    {
        var index = Assert.Single(
            TestDb.CreateUnitOfWork().Context.Model.FindEntityType(typeof(SalesInvoice))!.GetIndexes(),
            i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SalesInvoice.InvoiceNumber)]));

        Assert.False(index.IsUnique);
        Assert.Null(index.GetFilter());
    }

    /// <summary>
    /// S-1 da conferência real: a devolução do cliente relê, dentro da transação, se o número e a série da nota já estão em
    /// outro documento do mesmo cliente (<c>CustomerTaxDocumentChecks.EnsureCustomerNumberNotUsedAsync</c>). Sem índice a
    /// busca varria a tabela e esperava atrás da linha não gravada de outra devolução (3 s, erro 1222, medido na cópia).
    /// Número, série e cliente na chave do índice: o número sozinho casa com as NF-e próprias de mesmo número. Não é único
    /// (a nota cancelada guarda o número; documentos antigos) e não é filtrado (a consulta aceita status nulo).
    /// </summary>
    [Fact]
    public void Sales_invoice_has_a_non_unique_unfiltered_index_on_the_tax_document_number_series_and_customer()
    {
        var index = Assert.Single(
            TestDb.CreateUnitOfWork().Context.Model.FindEntityType(typeof(SalesInvoice))!.GetIndexes(),
            i => i.Properties.Select(p => p.Name).SequenceEqual([nameof(SalesInvoice.TaxDocumentNumber),
                nameof(SalesInvoice.TaxDocumentSeries), nameof(SalesInvoice.CardCode)]));

        Assert.False(index.IsUnique);
        Assert.Null(index.GetFilter());
    }
}
