using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// Esboço da nota no ERP que acompanha o documento de saída Confirmado (GAC-1226 parte B): nasce quando o
/// documento fica Confirmado e é apagado quando deixa de estar. Chamado dentro da transação de negócio,
/// imediatamente antes do commit. Em STANDALONE o registrado é <see cref="NullSalesInvoiceErpDraft"/>.
/// </summary>
public interface ISalesInvoiceErpDraft
{
    /// <summary>
    /// Fora de escopo (filial desligada, tipo "Outro", documento solto) ou já com esboço: não faz nada. Venda: esboço de
    /// nota de saída. Devolução marcada para nota com a venda emitida pelo Siagro no ERP: esboço de nota de crédito
    /// baseado na nota da venda (GAC-1226 fatia 2).
    /// </summary>
    Task CreateAsync(SalesInvoice invoice, string userName);

    /// <summary>Sem esboço: não faz nada. Falha do ERP sobe (a operação do Siagro falha junto).</summary>
    Task DeleteAsync(SalesInvoice invoice, string userName);

    /// <summary>
    /// Desfaz o esboço criado por <see cref="CreateAsync"/> nesta mesma operação, quando a transação de negócio
    /// falhou depois dele (ex.: commit). Melhor esforço: nunca lança.
    /// </summary>
    Task CompensateAsync(SalesInvoice invoice, string userName);
}

/// <summary>STANDALONE: não há ERP onde criar esboço.</summary>
public sealed class NullSalesInvoiceErpDraft : ISalesInvoiceErpDraft
{
    public Task CreateAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;

    public Task DeleteAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;

    public Task CompensateAsync(SalesInvoice invoice, string userName) => Task.CompletedTask;
}
