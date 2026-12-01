using SiagroB1.Domain.Entities;

namespace SiagroB1.Application.Services.PurchaseInvoices;

/// <summary>
/// A nota do Documento de Entrada no ERP (GAC-1226 fatia 3, spec §6.2 e §8): em SAPB1, a nota do fornecedor lançada como
/// nota de entrada (A/P invoice) pela confirmação; no STANDALONE, nada (<see cref="NullPurchaseInvoiceErpDocument"/>).
/// O Confirmar chama na ordem: <see cref="LockAsync"/> → leitura e validações do Siagro →
/// <see cref="PostsOnConfirmAsync"/> → <see cref="EnsureCanPostAsync"/> → efeitos do Siagro → <see cref="PostAsync"/> →
/// gravação → <see cref="PostSavedAsync"/> ou <see cref="PostNotSavedAsync"/>.
/// </summary>
public interface IPurchaseInvoiceErpDocument
{
    /// <summary>
    /// Trava do documento (a mesma <c>nfe:{Key}</c> da venda), tomada ANTES de ler o documento. Sem ERP: nulo. A trava é
    /// de sessão e não é reentrante: nada chamado debaixo dela pode tomá-la de novo.
    /// </summary>
    Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey);

    /// <summary>O Confirmar deste documento lança no ERP? (spec §6.1)</summary>
    Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice);

    /// <summary>
    /// Só leitura, antes de qualquer efeito do Siagro: regras do lançamento e duplicidade no ERP. Recusa com
    /// <c>DefaultException</c>.
    /// </summary>
    Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines);

    /// <summary>Último passo antes de gravar: cria, confere, efetiva e lê de volta. Altera invoice e lines; não grava.</summary>
    Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName);

    /// <summary>A gravação do Siagro deu certo depois de <see cref="PostAsync"/>. Nunca lança.</summary>
    Task PostSavedAsync(PurchaseInvoice invoice);

    /// <summary>
    /// A gravação do Siagro falhou (ou algo depois de <see cref="PostAsync"/> lançou). Nunca lança. Devolve se a nota já
    /// estava lançada no ERP (o Confirmar troca então a exceção crua pela mensagem de "lançada, mas não gravada").
    /// </summary>
    Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure);
}

/// <summary>Sem ERP (STANDALONE): sem trava, nada lança, nada a fazer.</summary>
public sealed class NullPurchaseInvoiceErpDocument : IPurchaseInvoiceErpDocument
{
    public Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey) => Task.FromResult<IAsyncDisposable?>(null);

    public Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice) => Task.FromResult(false);

    public Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines) => Task.CompletedTask;

    public Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName) =>
        Task.CompletedTask;

    public Task PostSavedAsync(PurchaseInvoice invoice) => Task.CompletedTask;

    public Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure) => Task.FromResult(false);
}
