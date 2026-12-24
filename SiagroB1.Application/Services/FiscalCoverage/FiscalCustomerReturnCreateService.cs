using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;
using SiagroB1.Infra.FiscalCoverage;
using SiagroB1.Infra.Queries;

namespace SiagroB1.Application.Services.FiscalCoverage;

/// <summary>
/// Registra a devolução do cliente (GAC-1226 parte B, spec §5.1, §5.2, §6 e §7): um <see cref="SalesInvoiceType.FiscalReturn"/>
/// cuja NF foi emitida pelo CLIENTE (<see cref="SalesInvoice.TaxDocumentIssuedByThirdParty"/>), com NF nossa citada
/// opcional. Numa transação só, no molde do <see cref="FiscalAdjustmentsCreateService"/>: criar → gravar a nota do cliente →
/// confirmar (Deferred: sem esboço baseado; o título nasce aqui) → ratear (Deferred, com sinal) → nota de crédito externa
/// no SAP (<see cref="SapSalesReturnTaxDocumentService.RegisterNewAsync"/>) → commit. Uma recusa do SAP, do rateio ou do
/// commit não deixa documento, linha, vínculo nem título; o que o SAP já recebeu é desfeito por
/// <see cref="SapSalesReturnTaxDocumentService.CompensateNewAsync"/> (nota de crédito cancelada, esboço apagado).
/// <para>
/// A nota do cliente é gravada no documento DEPOIS da criação (que zera <c>TaxDocumentIssuedByThirdParty</c> e
/// <c>TaxDocumentIssueDate</c> em <see cref="SalesInvoiceNfeLock.ResetIssuanceFields"/>) e ANTES da confirmação e do rateio:
/// os dois decidem pelo documento gravado (título sem contrato quando não há NF citada; rateio com sinal da devolução do
/// cliente).
/// </para>
/// <para>
/// Travas, logo depois do Begin e nesta ordem: a da chave de acesso da nota do cliente
/// (<see cref="IFiscalAdjustmentLineLock.LockAccessKeyAsync"/>; sem índice único, é o que impede duas registrações da mesma
/// nota), a do número e série do cliente (<see cref="IFiscalAdjustmentLineLock.LockCustomerNumberAsync"/>; a mesma NF com
/// outra chave) e, com NF citada, a da linha dela (a mesma da devolução fiscal própria e da devolução física), com o teto
/// relido; depois delas, a chave e o número são relidos (<see cref="CustomerTaxDocumentChecks.EnsureAccessKeyNotUsedAsync"/>,
/// <see cref="CustomerTaxDocumentChecks.EnsureCustomerNumberNotUsedAsync"/>).
/// </para>
/// </summary>
public class FiscalCustomerReturnCreateService(
    IUnitOfWork db,
    IConfiguration configuration,
    SalesInvoicesCreateService create,
    SalesInvoicesConfirmService confirm,
    FiscalAdjustmentLinksService links,
    IUsage usages,
    IItemService items,
    IBusinessPartnerService partners,
    CustomerTaxDocumentChecks taxDocumentChecks,
    NfeIssuanceGate issuanceGate,
    TimeProvider clock,
    ILogger<FiscalCustomerReturnCreateService> logger,
    IFiscalAdjustmentLineLock lineLock,
    SapSalesReturnTaxDocumentService? sapTaxDocument = null,
    SapItemSalesUnitReader? salesUnits = null)
{
    private const int SettingsKey = 1;
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Unidade da devolução do cliente sem NF citada: a quantidade é digitada em kg (decisão do plano).</summary>
    public const string CustomerReturnUnit = "KG";

    public async Task<Guid> ExecuteAsync(CustomerReturnCreateRequest request, string userName)
    {
        // Regra 1: SAPB1, cobertura, "Ajustes fiscais" ligado e o serviço do SAP presente (STANDALONE não o registra).
        var settings = await EnsureEnabledAsync();

        // Regra 2: texto fiscal e rateio sem entrega repetida.
        if (request.TaxPayerComments?.Trim() is { Length: > FiscalAdjustmentsCreateService.TaxPayerCommentsMaxLength })
            throw new DefaultException(
                $"O texto fiscal passa de {FiscalAdjustmentsCreateService.TaxPayerCommentsMaxLength.ToString("N0", PtBr)} caracteres.");
        await FiscalAdjustmentDocumentRules.EnsureNoRepeatedDeliveryAsync(db.Context, request.Allocations);

        // Regra 3: cliente e filial.
        var customer = await partners.GetByIdAsync(request.CardCode)
                       ?? throw new DefaultException($"Cliente {request.CardCode} não encontrado.");
        if (!await db.Context.Branchs.AsNoTracking().AnyAsync(b => b.Code == request.BranchCode))
            throw new DefaultException($"Filial {request.BranchCode} não encontrada.");

        // Regra 4: NF citada (produto, unidade e utilização da linha dela) ou o produto e a utilização escolhidos, em kg.
        SalesInvoice? origin = null;
        SalesInvoiceItem? originLine = null;
        string itemCode, unit;
        int? usageCode;
        if (request.OriginInvoiceKey is { } originKey)
        {
            origin = await db.Context.SalesInvoices.AsNoTracking()
                         .Include(i => i.Items)
                         .FirstOrDefaultAsync(i => i.Key == originKey)
                     ?? throw new NotFoundException("NF citada não encontrada.");
            var number = FiscalAdjustmentDocumentRules.NoteNumber(origin);
            FiscalAdjustmentDocumentRules.EnsureCitedNote(origin, number, requireSiagroIssued: false);
            if (origin.CardCode != request.CardCode)
                throw new DefaultException($"A NF {number} é de outro cliente.");
            if (origin.BranchCode != request.BranchCode)
                throw new DefaultException($"A NF {number} é da filial {origin.BranchCode}.");
            originLine = FiscalAdjustmentDocumentRules.OriginLine(origin, request.OriginItemKey, number);
            itemCode = originLine.ItemCode ?? string.Empty;
            unit = originLine.UnitOfMeasureCode ?? string.Empty;
            usageCode = originLine.UsageCode;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.ItemCode))
                throw new DefaultException("Informe o produto.");
            itemCode = request.ItemCode.Trim();
            if (await items.GetByIdAsync(itemCode) is null)
                throw new DefaultException($"Produto {itemCode} não encontrado.");
            if (request.UsageCode is not { } chosenUsage)
                throw new DefaultException("Informe a utilização.");
            if (await usages.GetByIdAsync(chosenUsage) is null)
                throw new DefaultException($"A utilização {chosenUsage} não existe no SAP.");
            usageCode = chosenUsage;
            unit = CustomerReturnUnit;
        }

        // Regra 4b: a linha da nota de crédito vai ao SAP sem unidade, e o SAP lê a quantidade na unidade de venda do item.
        // Só em KG o número enviado é o certo (S-4 da conferência real). Leitura do SAP por SQL, antes da transação.
        await EnsureSoldInKgAsync(itemCode);

        // Regra 5: quantidade, valor e preço de 6 casas que fecha com o valor.
        var quantity = FiscalAdjustmentDocumentRules.Scaled(request.Quantity, 3,
            FiscalAdjustmentsCreateService.QuantityScaleMessage);
        if (quantity <= 0m)
            throw new DefaultException("Informe a quantidade devolvida.");
        var amount = FiscalAdjustmentDocumentRules.Scaled(request.Amount, 2, FiscalAdjustmentsCreateService.AmountScaleMessage);
        if (amount <= 0m)
            throw new DefaultException("Informe o valor da nota do cliente.");
        var unitPrice = FiscalAdjustmentDocumentRules.UnitPrice(amount, quantity);

        // Regra 6: recusa antecipada do teto da linha citada; a que vale é a de dentro da transação, depois da trava.
        if (originLine is not null)
            await FiscalAdjustmentDocumentRules.EnsureWithinOriginLineAsync(db.Context, originLine, quantity);

        // Regra 7: a nota do cliente (chave, número/série, emitente, data, chave não usada).
        var checkedDocument = await taxDocumentChecks.EnsureAsync(new CustomerTaxDocument(request.CardCode,
            request.AccessKey, request.Number, request.Series, request.IssueDate,
            EarliestIssueDate: origin is not null ? origin.InvoiceDate : settings.StartDate,
            IssueDateMessage: origin is not null
                ? SalesReturnInformTaxDocumentService.IssueDateMessageFor(origin.InvoiceDate)
                : string.Create(CultureInfo.InvariantCulture,
                    $"A data de emissão não pode ser anterior ao início da cobertura fiscal ({settings.StartDate:dd/MM/yyyy}) nem posterior a hoje."),
            IgnoreInvoiceKey: null));
        // Mesmo número e série do mesmo cliente com outra chave: o SAP aceita (S-1), então a recusa é daqui.
        await taxDocumentChecks.EnsureCustomerNumberNotUsedAsync(request.CardCode, checkedDocument);

        // Regra 8: a filial lança a nota de crédito pelo Siagro (o mesmo portão da devolução fiscal própria).
        if (!await issuanceGate.IsActiveForDocumentAsync(request.BranchCode, null, SalesInvoiceType.FiscalReturn,
                TaxDocumentKind.Nfe, true))
            throw new DefaultException(
                $"A filial {request.BranchCode} não emite NF-e pelo Siagro: devolução do cliente não registrada.");

        // Regra 9: o documento.
        var invoice = await NewDocumentAsync(request, customer.CardName, origin, originLine, itemCode, unit, usageCode,
            quantity, unitPrice);
        var taxDocument = new InformTaxDocumentRequest(invoice.Key, checkedDocument.Number, checkedDocument.Series,
            checkedDocument.AccessKey, request.IssueDate);

        // Regra 10: a transação.
        var sapCalled = false;
        try
        {
            await db.BeginTransactionAsync();

            // Ordem fixa das travas (chave → número do cliente → linha), para duas registrações não se travarem em cruz.
            // A chave não tem índice único: duas registrações da mesma nota do cliente se enfileiram aqui (com ou sem NF
            // citada). A do número pega a mesma NF com chaves diferentes, que a da chave não enfileira.
            await lineLock.LockAccessKeyAsync(checkedDocument.AccessKey);
            await lineLock.LockCustomerNumberAsync(request.CardCode, checkedDocument.Number, checkedDocument.Series);

            // Duas devoluções sobre a mesma linha citada se enfileiram e a segunda enxerga a primeira.
            if (originLine is not null)
            {
                await lineLock.LockAsync(originLine.Key!.Value);
                await FiscalAdjustmentDocumentRules.EnsureWithinOriginLineAsync(db.Context, originLine, quantity);
            }

            // A chave relida depois da trava: a segunda registração da mesma nota enxerga a primeira.
            await taxDocumentChecks.EnsureAccessKeyNotUsedAsync(checkedDocument.AccessKey);
            await taxDocumentChecks.EnsureCustomerNumberNotUsedAsync(request.CardCode, checkedDocument);

            await create.ExecuteAsync(invoice, userName, CommitMode.Deferred, nfeReturn: true, fiscalAdjustment: true);

            // DEPOIS da criação (que zera os campos da nota em ResetIssuanceFields) e ANTES de confirmar e ratear.
            invoice.TaxDocumentNumber = checkedDocument.Number;
            invoice.TaxDocumentSeries = checkedDocument.Series;
            invoice.ChangeAccessKey(checkedDocument.AccessKey);
            invoice.TaxDocumentIssueDate = request.IssueDate;
            invoice.TaxDocumentIssuedByThirdParty = true;
            await db.SaveChangesAsync();

            // Ramo só fiscal da confirmação; em Deferred ela não cria esboço baseado. O título nasce aqui (Tarefa 5).
            await confirm.ExecuteAsync(invoice.Key, userName, CommitMode.Deferred);

            if (request.Allocations.Count > 0)
            {
                await links.AddAsync(invoice.Key, request.Allocations, userName, CommitMode.Deferred);
                await db.SaveChangesAsync();
            }

            // Por último: a nota de crédito externa, criada e efetivada; grava o esboço e a nota no documento.
            sapCalled = true;
            await sapTaxDocument!.RegisterNewAsync(invoice, origin, taxDocument, userName);

            await db.CommitAsync();
        }
        catch (Exception e)
        {
            // Antes do rollback, com o documento em memória (esboço/nota que o SAP devolveu): melhor esforço, nunca lança.
            if (sapCalled) await sapTaxDocument!.CompensateNewAsync(invoice, userName);
            await db.RollbackAsync();
            if (e is DefaultException)
                logger.LogWarning("Devolução do cliente {Number} não registrada: {Message}", taxDocument.Number, e.Message);
            else
                logger.LogError(e, "Devolução do cliente {Number} não registrada: {Message}", taxDocument.Number, e.Message);

            if (FiscalCoverageManualGuard.IsConcurrencyConflict(e))
                throw new DefaultException(FiscalCoverageManualGuard.ConcurrencyConflictMessage);
            throw;
        }

        return invoice.Key;
    }

    /// <summary>
    /// Unidade de venda do item no SAP (<c>OITM.SalUnitMsr</c>) = KG, sem diferença de caixa nem de espaços. Sem o leitor
    /// (registro do SAP faltando), sem o item no OITM ou sem unidade: não há como garantir, e a devolução é recusada.
    /// </summary>
    private async Task EnsureSoldInKgAsync(string itemCode)
    {
        var salesUnit = salesUnits is null ? null : (await salesUnits.SalesUnitAsync(itemCode))?.Trim();
        if (string.IsNullOrEmpty(salesUnit))
            throw new DefaultException(
                $"O produto {itemCode} está sem unidade de venda no SAP. A devolução do cliente só é lançada para produto em KG.");
        if (!string.Equals(salesUnit, CustomerReturnUnit, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException(
                $"O produto {itemCode} não está em KG no SAP ({salesUnit}). A devolução do cliente só é lançada para produto em KG.");
    }

    private async Task<FiscalCoverageManualGuard.Settings> EnsureEnabledAsync()
    {
        var settings = await FiscalCoverageManualGuard.TrySettingsAsync(db.Context, configuration)
                       ?? throw new DefaultException(FiscalAdjustmentsCreateService.DisabledMessage);

        var enabled = await db.Context.SapIntegrationSettings.AsNoTracking()
            .Where(s => s.Key == SettingsKey)
            .Select(s => s.FiscalAdjustmentsEnabled)
            .FirstOrDefaultAsync();
        if (!enabled || sapTaxDocument is null)
            throw new DefaultException(FiscalAdjustmentsCreateService.DisabledMessage);

        return settings;
    }

    /// <summary>Regra 9: cabeçalho do cliente e da filial, hoje em Brasília, NF-e, Pendente; uma linha sem contrato.</summary>
    private async Task<SalesInvoice> NewDocumentAsync(CustomerReturnCreateRequest request, string cardName,
        SalesInvoice? origin, SalesInvoiceItem? originLine, string itemCode, string unit, int? usageCode, decimal quantity,
        decimal unitPrice)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            InvoiceType = SalesInvoiceType.FiscalReturn,
            CardCode = request.CardCode,
            CardName = cardName,
            BranchCode = request.BranchCode,
            SalesInvoiceOriginKey = origin?.Key,
            ShipmentLoadKey = null,
            InvoiceDate = SapSalesInvoiceIssueService.BrasiliaToday(clock).ToDateTime(TimeOnly.MinValue),
            TaxDocumentKind = TaxDocumentKind.Nfe,
            InvoiceStatus = InvoiceStatus.Pending,
            TaxPayerComments = string.IsNullOrWhiteSpace(request.TaxPayerComments) ? null : request.TaxPayerComments.Trim(),
        };

        // Peso da própria devolução, em kg, como a devolução fiscal própria. Sem fator de kg, fica zero; o rateio recusa
        // depois, se houver.
        var itemComplement = await db.Context.ItemComplements.AsNoTracking().FirstOrDefaultAsync(c => c.ItemCode == itemCode);
        if (PurchaseFiscalReconciliationRules.KgFactor(unit, itemComplement) is { } factor)
            invoice.GrossWeight = invoice.NetWeight = decimal.Round(quantity * factor, 3, MidpointRounding.ToEven);

        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(),
            ItemCode = itemCode,
            ItemName = originLine?.ItemName,
            UnitOfMeasureCode = unit,
            Quantity = quantity,
            UnitPrice = unitPrice,
            UsageCode = usageCode,
            SalesInvoiceItemOriginKey = originLine?.Key,
            SalesContractKey = null,
        });
        return invoice;
    }
}
