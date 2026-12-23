using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Accounting.Postings;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// "Informar Nota Fiscal" na devolução de venda (GAC-1226, spec 2026-11-30 §6.4): quando o CLIENTE emite a nota da
/// devolução, o usuário digita número, série, chave e data. A nota informada não movimenta saldo (a confirmação já
/// movimentou) e exclui a NF-e própria: uma devolução tem no máximo uma nota.
/// </summary>
/// <remarks>
/// A nota é o que faz a devolução entrar na escrituração (spec §6.6): informar confere o mês fechado do estoque fiscal na
/// data de emissão e lança o 610/620 por ela (decisão do cliente em 30/11/2026); remover confere o mesmo mês e estorna.
/// </remarks>
public class SalesReturnInformTaxDocumentService(
    IUnitOfWork db, ISalesReturnErpTaxDocument erp, IBusinessPartnerService partners, TimeProvider? clock = null,
    FiscalStockPeriodGuard? periodGuard = null, IAccountingPostingService? accounting = null,
    NfeNumberReservationService? emissionLock = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);
    private readonly CustomerTaxDocumentChecks _checks = new(db, partners, clock);

    public const string NotTrackedMessage = "Este documento não é uma devolução com nota a informar.";
    public const string NotConfirmedMessage = "Confirme a devolução antes de informar a nota.";
    public const string IssuedMessage = "Esta devolução já tem NF-e emitida.";
    public const string ProcessingMessage = "A NF-e desta devolução está em processamento.";
    public const string VoidNfeMessage =
        "Esta devolução teve NF-e denegada, cancelada ou inutilizada: cancele a devolução e registre outra para informar a nota do cliente.";
    public const string AlreadyInformedMessage = "Esta devolução já tem a nota do cliente informada.";

    /// <summary>
    /// GAC-1226 I3: a devolução fiscal (só fiscal, parte A) sai pela nota do SAP. A devolução emitida pelo cliente é da
    /// parte B; até lá o "Informar" a recusa — senão apagaria o esboço baseado e lançaria uma nota de crédito externa.
    /// </summary>
    public const string FiscalReturnMessage =
        "A devolução fiscal própria sai pela nota do SAP; a devolução emitida pelo cliente se registra em Ajustes fiscais de venda → Registrar devolução do cliente.";
    public const string KeyLengthMessage = "A chave de acesso deve ter 44 dígitos.";
    public const string CheckDigitMessage = "Chave de acesso inválida: dígito verificador não confere.";
    public const string ModelMessage = "A chave de acesso não é de uma NF-e (modelo 55).";
    public const string NumberSeriesMessage = "O número e a série informados não conferem com a chave de acesso.";
    public const string IssuerMessage = "A chave de acesso não é de uma nota emitida pelo cliente desta devolução.";
    public const string NumberLengthMessage = "O número da nota deve ter até 9 dígitos.";
    public const string SeriesLengthMessage = "A série da nota deve ter até 3 dígitos.";

    /// <summary>
    /// Revisão final A-I2: a NF-e própria rejeitada guarda no documento o número reservado da série própria, e a
    /// inutilização é por documento (Cancelado + Rejeitado + número). Informar por cima apagaria o número de todo documento.
    /// </summary>
    public const string ReservedNumberMessage =
        "Esta devolução tem uma NF-e própria rejeitada com número reservado: cancele a devolução, inutilize a numeração " +
        "e registre outra devolução para informar a nota do cliente.";
    public const string RemovalNotAllowedMessage = "A nota informada não pode ser removida: cancele a nota de crédito no SAP.";
    public const string NothingToRemoveMessage = "Esta devolução não tem nota informada.";

    public const string LockUnavailableMessage = "Não foi possível obter a trava de emissão deste documento. Tente de novo.";

    /// <remarks>
    /// Tudo sob a trava de emissão do documento (a mesma do "Transmitir NF-e", <c>nfe:{Key}</c>), tomada ANTES de ler o
    /// documento: a conferência "nota pendente, sem NF-e em processamento" e a gravação no ERP (em SAPB1, troca de esboço e
    /// efetivação) nunca correm junto com uma transmissão do mesmo documento. Vale nos dois modos.
    /// </remarks>
    public async Task<SalesInvoice> InformAsync(InformTaxDocumentRequest request, string userName)
    {
        await using var _ = await AcquireEmissionLockAsync(request.SalesInvoiceKey);

        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == request.SalesInvoiceKey)
            ?? throw new NotFoundException("Documento de saída não encontrado.");

        EnsureCanInform(invoice);

        var originDate = await OriginDateAsync(invoice);
        var checkedDocument = await _checks.EnsureAsync(new CustomerTaxDocument(invoice.CardCode, request.AccessKey,
            request.Number, request.Series, request.IssueDate, originDate, IssueDateMessageFor(originDate), invoice.Key));
        var accessKey = checkedDocument.AccessKey;

        // A devolução entra no estoque fiscal na data de emissão da nota: mês fechado recusa.
        if (await _periodGuard.SalesMovesStockAsync(invoice.Key))
            await _periodGuard.EnsureOpenIfDatedAsync(invoice.BranchCode, request.IssueDate);

        var normalized = request with
        {
            Number = checkedDocument.Number,
            Series = checkedDocument.Series,
            AccessKey = accessKey,
        };

        // Antes de gravar: se o ERP recusar, nada muda no Siagro.
        await erp.RegisterAsync(invoice, normalized, userName);

        invoice.TaxDocumentNumber = normalized.Number;
        invoice.TaxDocumentSeries = normalized.Series;
        invoice.ChangeAccessKey(accessKey);
        invoice.TaxDocumentIssueDate = request.IssueDate;
        invoice.TaxDocumentIssuedByThirdParty = true;

        // Contabilização da devolução pela data de emissão informada, no mesmo SaveChanges: LP com erro recusa.
        if (accounting is not null)
            await SalesInvoiceAccountingPosting.PostAsync(db, accounting, invoice, await LinesAsync(invoice), userName);

        await db.SaveChangesAsync();

        return invoice;
    }

    /// <summary>Trava ocupada: a mensagem da própria trava ("em andamento"); falha ao abri-la: mensagem de negócio.</summary>
    private async Task<IAsyncDisposable?> AcquireEmissionLockAsync(Guid key)
    {
        if (emissionLock is null)
            return null;

        try
        {
            return await emissionLock.AcquireEmissionLockAsync(key);
        }
        catch (DefaultException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new DefaultException(LockUnavailableMessage);
        }
    }

    private Task<List<SalesInvoiceItem>> LinesAsync(SalesInvoice invoice) =>
        db.Context.SalesInvoicesItems.Where(l => l.SalesInvoiceKey == invoice.Key).ToListAsync();

    public async Task<SalesInvoice> RemoveAsync(Guid salesInvoiceKey, string userName)
    {
        var invoice = await db.Context.SalesInvoices.FirstOrDefaultAsync(i => i.Key == salesInvoiceKey)
            ?? throw new NotFoundException("Documento de saída não encontrado.");

        if (SalesReturnTaxDocument.StateOf(invoice) != SalesReturnTaxDocumentState.Informed)
            throw new DefaultException(NothingToRemoveMessage);

        if (!erp.AllowsRemoval)
            throw new DefaultException(RemovalNotAllowedMessage);

        // A devolução sai do estoque fiscal da data da nota informada: mês fechado recusa.
        await _periodGuard.EnsureOpenAsync(invoice);

        // Estorno do 610/620 lançado com a nota (sem lançamento vivo, não faz nada), antes de limpar os campos.
        if (accounting is not null)
            await SalesInvoiceAccountingPosting.ReverseAsync(db, accounting, invoice, await LinesAsync(invoice), DateTime.Today, userName);

        invoice.TaxDocumentNumber = null;
        invoice.TaxDocumentSeries = null;
        invoice.ChangeAccessKey(null);
        invoice.TaxDocumentIssueDate = null;
        invoice.TaxDocumentIssuedByThirdParty = false;
        await db.SaveChangesAsync();

        return invoice;
    }

    private static void EnsureCanInform(SalesInvoice invoice)
    {
        // Antes do estado: a devolução fiscal também é IsNfeReturn e passaria como "nota pendente".
        if (invoice.InvoiceType == SalesInvoiceType.FiscalReturn)
            throw new DefaultException(FiscalReturnMessage);

        switch (SalesReturnTaxDocument.StateOf(invoice))
        {
            case SalesReturnTaxDocumentState.NotTracked:
                throw new DefaultException(NotTrackedMessage);
            case SalesReturnTaxDocumentState.Informed:
                throw new DefaultException(AlreadyInformedMessage);
            case SalesReturnTaxDocumentState.Issued:
                throw new DefaultException(IssuedMessage);
            case SalesReturnTaxDocumentState.Processing:
                throw new DefaultException(ProcessingMessage);
        }

        if (invoice.InvoiceStatus != InvoiceStatus.Confirmed)
            throw new DefaultException(NotConfirmedMessage);

        // NF-e própria denegada, cancelada ou inutilizada: o número dela segue declarado como NF-e da empresa (SPED,
        // pela chave gravada) e o documento fica fora dos livros. A nota do cliente vai numa devolução nova.
        if (invoice.NfeStatus is NfeStatus.Denied or NfeStatus.Cancelled or NfeStatus.Voided)
            throw new DefaultException(VoidNfeMessage);

        // Número da série própria reservado pela emissão (cNF gravado, ou rejeitada com o número no documento; a rejeição
        // 539 solta a reserva e limpa os dois, e aí informar segue permitido). Em SAPB1 o número vem da nota de crédito
        // do SAP (SapDocEntry), que a sequência do SAP controla: o caminho de lá decide.
        if (invoice.SapDocEntry is null
            && (invoice.NfeRandomCode is not null
                || (invoice.NfeStatus == NfeStatus.Rejected && !string.IsNullOrWhiteSpace(invoice.TaxDocumentNumber))))
            throw new DefaultException(ReservedNumberMessage);
    }

    /// <summary>Data da nota de origem (a venda devolvida), quando há origem.</summary>
    private async Task<DateTime?> OriginDateAsync(SalesInvoice invoice) =>
        invoice.SalesInvoiceOriginKey is { } originKey
            ? await db.Context.SalesInvoices.AsNoTracking()
                .Where(i => i.Key == originKey).Select(i => i.InvoiceDate).FirstOrDefaultAsync()
            : null;

    /// <summary>Texto da recusa da data de emissão, pela regra que vale para o documento.</summary>
    public static string IssueDateMessageFor(DateTime? originDate) => originDate is { } sale
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"A data de emissão não pode ser anterior à data da nota de origem ({sale:dd/MM/yyyy}) nem posterior a hoje.")
        : "A data de emissão não pode ser posterior a hoje.";
}
