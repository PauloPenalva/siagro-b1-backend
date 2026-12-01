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
    /// <param name="adoptOnly">Só adoção (sincronização, "Atualizar situação"): sem nota viva de uma tentativa anterior do
    /// documento, recusa — nunca lança uma nota nova.</param>
    Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, bool adoptOnly = false);

    /// <summary>Último passo antes de gravar: cria, confere, efetiva e lê de volta. Altera invoice e lines; não grava.</summary>
    /// <param name="adoptOnly">Só adoção: sem nota viva de uma tentativa anterior do documento, recusa ANTES de abrir pedido
    /// ou escrever na Service Layer.</param>
    Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName, bool adoptOnly = false);

    /// <summary>A gravação do Siagro deu certo depois de <see cref="PostAsync"/>. Nunca lança.</summary>
    Task PostSavedAsync(PurchaseInvoice invoice);

    /// <summary>
    /// A gravação do Siagro falhou (ou algo depois de <see cref="PostAsync"/> lançou). Nunca lança. Devolve se a nota já
    /// estava lançada no ERP (o Confirmar troca então a exceção crua pela mensagem de "lançada, mas não gravada").
    /// </summary>
    Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure);

    /// <summary>
    /// Cancela a nota de entrada do documento no ERP (invoice.SapDocEntry). Só fala com o ERP: quem limpa o documento é o
    /// chamador. Estornar e Cancelar chamam por ÚLTIMO, depois de todas as regras do Siagro e dentro da transação: a nota
    /// cancelada não volta. Recusa com <c>DefaultException</c> (a nota continua viva).
    /// </summary>
    Task CancelAsync(PurchaseInvoice invoice, string userName);

    /// <summary>
    /// A gravação do Siagro falhou DEPOIS de <see cref="CancelAsync"/> ter cancelado a nota (o chamador já fez o rollback).
    /// Deixa o rastro (pedido e aviso no documento) para a próxima tentativa ou a sincronização concluírem. Nunca lança.
    /// </summary>
    Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure);

    /// <summary>Exclusão do documento Pendente: apaga o esboço aberto que uma tentativa deixou; nota viva recusa.</summary>
    Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName);

    /// <summary>
    /// Cancelamento do documento Pendente: o mesmo da exclusão (esboço aberto apagado), e nota viva de uma tentativa
    /// anterior recusa — cancelar deixaria no ERP uma nota viva sem documento.
    /// </summary>
    Task CancelLeftoverAsync(PurchaseInvoice invoice, string userName);

    /// <summary>
    /// Rodada residual RR1: a tentativa mais recente de lançar a nota deste documento ainda está pendente no ERP (nota viva,
    /// esboço aberto ou pedido incerto dentro do tempo mínimo)? É o que impede trocar emissor, tipo, modelo e filial. Só
    /// leitura. Sem ERP: nunca (nada é consultado).
    /// </summary>
    Task<bool> HasPendingAttemptAsync(PurchaseInvoice invoice) => Task.FromResult(false);
}

/// <summary>Sem ERP (STANDALONE): sem trava, nada lança, nada a fazer.</summary>
public sealed class NullPurchaseInvoiceErpDocument : IPurchaseInvoiceErpDocument
{
    public Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey) => Task.FromResult<IAsyncDisposable?>(null);

    public Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice) => Task.FromResult(false);

    public Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, bool adoptOnly = false) =>
        Task.CompletedTask;

    public Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName,
        bool adoptOnly = false) => Task.CompletedTask;

    public Task PostSavedAsync(PurchaseInvoice invoice) => Task.CompletedTask;

    public Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure) => Task.FromResult(false);

    public Task CancelAsync(PurchaseInvoice invoice, string userName) => Task.CompletedTask;

    public Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure) => Task.CompletedTask;

    public Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName) => Task.CompletedTask;

    public Task CancelLeftoverAsync(PurchaseInvoice invoice, string userName) => Task.CompletedTask;
}
