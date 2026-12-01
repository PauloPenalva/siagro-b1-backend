using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;

namespace SiagroB1.Application.Services.Nfe;

/// <summary>"Concluir confirmação": refaz a confirmação de um documento com NF-e já autorizada.</summary>
public abstract class NfeCompleteConfirmationServiceBase<TDocument>(
    INfeDocumentStore<TDocument> store, NfeResultHandlerBase<TDocument> resultHandler)
    where TDocument : class, INfeDocument
{
    public async Task<NfeIssueOutcomeDto> ExecuteAsync(Guid key, string userName)
    {
        var invoice = await store.FindReadOnlyAsync(key) ?? throw new NotFoundException(store.NotFoundMessage);

        if (invoice.NfeStatus != NfeStatus.Authorized
            || (invoice.InvoiceStatus != InvoiceStatus.Pending && !HasPendingCompletion(invoice)))
            throw new DefaultException(NothingToCompleteMessage);

        return await resultHandler.ConfirmAsync(key, userName);
    }

    /// <summary>Recusa quando não há confirmação a concluir; o tipo que aceita outros casos diz quais.</summary>
    protected virtual string NothingToCompleteMessage => "Só documento com NF-e autorizada e ainda Pendente tem confirmação a concluir.";

    /// <summary>Documento já confirmado cujo passo da NF-e autorizada falhou (ex.: contabilização da devolução).</summary>
    protected virtual bool HasPendingCompletion(TDocument document) => false;
}
