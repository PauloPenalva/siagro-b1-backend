using SiagroB1.Application.Services.Accounting;
using SiagroB1.Application.Services.StorageInvoices;
using SiagroB1.Application.Services.StorageCustody;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Services.DocNumbers;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;

namespace SiagroB1.Application.Services.SalesInvoices;

public class SalesInvoicesCreateService(
    IUnitOfWork db,
    IBusinessPartnerService businessPartnerService,
    IItemService itemService,
    DocNumberSequenceService numberSequenceService,
    SalesInvoicesUsageGuardService usageGuard,
    SalesInvoicesCfopResolveService cfopResolve,
    SalesInvoicesTaxApplyService taxApply,
    SalesInvoicesFiscalComplementApplier fiscalComplement,
    ILogger<SalesInvoicesCreateService> logger,
    AccountingAssignmentValidator? dimensionValidator = null,
    AccountingAssignmentDefaultsResolver? dimensionDefaults = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
{
    public async Task ExecuteAsync(
        SalesInvoice salesInvoice, string userName, CommitMode commitMode = CommitMode.Auto, bool nfeReturn = false,
        bool fiscalAdjustment = false)
    {
        // fiscalAdjustment: entrada interna do FiscalAdjustmentsCreateService (complemento e devolução fiscal); o
        // controller nunca a passa.
        if (salesInvoice.Items.Count == 0)
            throw new ApplicationException("Items can not be empty.");

        // O CT-e é só documento de entrada (spec 2026-10-17): o enum é compartilhado, o documento de saída o recusa.
        if (salesInvoice.TaxDocumentKind == TaxDocumentKind.Cte)
            throw new DefaultException("CT-e não é documento de saída.");

        // Complemento de ICMS (spec 2026-10-18): nasce só da ação na nota original (SalesInvoicesCreateIcmsComplementService,
        // que não passa por aqui). Um POST cru criaria um complemento órfão — sem original, sem vínculo nas linhas.
        if (salesInvoice.InvoiceType == SalesInvoiceType.IcmsComplement)
            throw new DefaultException(SalesInvoiceIcmsComplementLock.CreateMessage);

        // Complemento e devolução fiscal (GAC-1226 parte A): só o FiscalAdjustmentsCreateService os cria, com as regras da
        // NF citada, do teto e do esboço no SAP. O POST cru os recusa, como o complemento de ICMS acima.
        if (salesInvoice.InvoiceType.IsFiscalOnly() && !fiscalAdjustment)
            throw new DefaultException(SalesInvoiceFiscalOnlyLock.CreateMessage);

        // Frete, seguro, desconto e outras despesas da linha (spec 2026-10-05 §5): recusa antes de qualquer gravação,
        // em toda filial.
        foreach (var item in salesInvoice.Items)
            InvoiceLineChargeRules.Ensure(item);

        // Dimensões gerenciais: cabeçalho pelo parceiro; linhas pelo cabeçalho, parceiro e natureza. Antes de numerar:
        // a recusa não pode consumir número. No-op fora do STANDALONE.
        await AccountingAssignmentWiring.ApplyAsync(dimensionDefaults, dimensionValidator, salesInvoice, null,
            salesInvoice.CardCode, previous: null, documentDate: salesInvoice.InvoiceDate);
        foreach (var item in salesInvoice.Items)
            await AccountingAssignmentWiring.ApplyAsync(dimensionDefaults, dimensionValidator, item, salesInvoice,
                salesInvoice.CardCode, previous: null, documentDate: salesInvoice.InvoiceDate, itemCode: item.ItemCode);

        // Os campos da NF-e só a emissão escreve: um corpo com "Autorizada" passaria pela guarda
        // da confirmação direta.
        SalesInvoiceNfeLock.ResetIssuanceFields(salesInvoice);

        // Só o "Devolver" (SalesInvoicesNfeReturnCreateService) marca a devolução com NF-e própria;
        // o corpo da API nunca — senão um POST tiraria a nota da confirmação direta. A devolução fiscal (GAC-1226 parte A)
        // nasce marcada pelo caminho dela; o complemento nunca.
        salesInvoice.IsNfeReturn = nfeReturn && salesInvoice.InvoiceType.IsReturnDocument();

        // O tipo só vale para o documento Normal: a devolução própria é NF-e, a do cliente não usa o campo.
        if (salesInvoice.InvoiceType != SalesInvoiceType.Normal)
            salesInvoice.TaxDocumentKind = TaxDocumentKind.Nfe;

        // Natureza de operação e CFOP são resolvidos ANTES de qualquer gravação: os dois
        // rejeitam com mensagem de negócio, e não faz sentido numerar um documento que não
        // vai nascer. Vale para o documento avulso e para o faturamento de romaneio — o
        // laço de romaneios abaixo já é no-op quando SalesTransactions está vazio, que é
        // exatamente o caso avulso.
        //
        // A natureza é de LINHA: cada item resolve o próprio CFOP, e um documento pode
        // misturar naturezas (venda numa linha, complemento em outra).
        //
        // A lista vem PARCIAL quando o romaneio fatura em base sem natureza padrão: as linhas
        // ausentes ficam sem natureza e sem CFOP, de propósito.
        //
        // Complemento fiscal do contrato antes da natureza: na filial que emite NF-e ele decide a natureza e a
        // condição (spec 2026-10-07 §4.2), e recusa o contrato sem complemento — também antes de numerar.
        await fiscalComplement.ApplyToDocumentAsync(salesInvoice);

        var lineUsages = await usageGuard.ValidateAsync(salesInvoice);

        // Nota de custódia (spec 2026-10-12 §4): só nasce pelo romaneio; grava o papel no cabeçalho. O complemento e a
        // devolução fiscal (GAC-1226 parte A) não têm romaneio, mesmo com a natureza de custódia herdada da NF citada:
        // nascem sem papel e sem vínculo de custódia.
        if (salesInvoice.InvoiceType.IsFiscalOnly())
        {
            salesInvoice.CustodyRole = StorageCustodyRole.None;
            salesInvoice.CustodyStorageTransactionKey = null;
        }
        else
            await StorageCustodyGuard.EnsureSalesAsync(db.Context, salesInvoice, salesInvoice.Items.ToList());

        // Documento nascido de romaneio — por CARGA ou pelo caminho legado. A coleção
        // SalesTransactions é vazia no documento de carga (ele chega ao romaneio pela carga),
        // então perguntá-la sozinha classificaria a carga como avulsa e LIGARIA a exigência de
        // CFOP: numa base sem natureza padrão o faturamento passaria a RECUSAR, que é
        // exatamente o que o <remarks> deste serviço diz que não pode acontecer.
        var fromShipmentBilling = SalesInvoiceOriginResolver.ConsumesShipments(salesInvoice);

        // Com a tributação da NF-e STANDALONE ativa, a cadeia fiscal volta a ser ESTRITA também
        // no romaneio: a tolerância abaixo existe para bases sem cadastro fiscal (SAPB1 recém-
        // implantada), e uma filial que emite NF-e não pode faturar com CFOP em branco.
        var taxActive = await taxApply.IsActiveForAsync(salesInvoice);
        var cfopByItem = new Dictionary<SalesInvoiceItem, string>();

        foreach (var (item, usage) in lineUsages)
        {
            // A devolução própria usa natureza de ENTRADA: o CFOP (1202/2202) sai do cálculo, e a
            // resolução de saída abaixo recusaria a natureza.
            if (!salesInvoice.IsNfeReturn)
            {
                var cfop = await ResolveCfopAsync(salesInvoice, usage, fromShipmentBilling && !taxActive,
                    sapDecidesCfop: salesInvoice.InvoiceType.IsFiscalOnly() && ErpMode.IsSapB1(configuration));

                if (cfop != null)
                {
                    cfopByItem[item] = cfop;
                }
            }

            // Nome desnormalizado vem do servidor, não da tela — mesmo tratamento de ItemName.
            item.UsageName = usage.Name;
        }

        // Tributos pela natureza, ANTES de numerar: as guardas recusam com mensagem de negócio e
        // não faz sentido consumir número de um documento que não vai nascer. Fora do try de
        // propósito — lá dentro a DefaultException viraria ApplicationException e perderia o 400.
        if (taxActive)
        {
            // Todo documento nasce Pendente (o try abaixo força o mesmo). Forçar ANTES do
            // cálculo: o status vem do corpo, e o cálculo só age em documento Pendente — um
            // "Confirmado" escolhido na tela faria a linha nascer sem imposto e sem CFOP.
            salesInvoice.InvoiceStatus = InvoiceStatus.Pending;
            await taxApply.ApplyAsync(salesInvoice, salesInvoice.Items);
        }

        try
        {
            salesInvoice.CreatedAt = DateTime.Now;
            salesInvoice.CreatedBy = userName;
            // Série escolhida (ou a padrão) e número digitado, se a série for manual. O catch
            // abaixo repassa a mensagem, então a recusa em pt-BR chega ao usuário.
            // Devolução gerada pelo sistema (sem número digitado) herda a série da origem, mas só se
            // ela ainda for automática e ativa; senão cai na série padrão em vez de recusar. Só a devolução física: o
            // complemento e a devolução fiscal (GAC-1226 parte A) também citam origem, mas usam a série escolhida.
            if (salesInvoice.InvoiceType == SalesInvoiceType.Return
                && salesInvoice.SalesInvoiceOriginKey.HasValue
                && string.IsNullOrWhiteSpace(salesInvoice.InvoiceNumber))
                salesInvoice.DocNumberKey =
                    await numberSequenceService.ResolveInheritedKeyAsync(salesInvoice.DocNumberKey);

            var assignment = await numberSequenceService.AssignAsync(new DocNumberRequest(
                TransactionCode.SalesInvoice, salesInvoice.DocNumberKey, salesInvoice.InvoiceNumber, 9,
                c => db.Context.SalesInvoices.AnyAsync(x => x.InvoiceNumber == c)));
            salesInvoice.DocNumberKey = assignment.DocNumberKey;
            salesInvoice.InvoiceNumber = assignment.Code;
            salesInvoice.InvoiceStatus = InvoiceStatus.Pending;
            var customer = await businessPartnerService.GetByIdAsync(salesInvoice.CardCode);
            salesInvoice.CardName = customer?.CardName;

            // Condição de pagamento padrão do cliente quando o documento chega sem ela — inclusive
            // no faturamento de romaneio. Em SAPB1 o parceiro não tem o campo: segue nulo, como hoje.
            // A devolução própria não tem pagamento (tPag 90): a condição do cliente só confundiria.
            // Com o complemento fiscal do contrato aplicado, a condição já veio dele e o ??= não a troca.
            if (!salesInvoice.IsNfeReturn)
                salesInvoice.PaymentConditionCode ??= customer?.PaymentConditionCode;
            salesInvoice.TruckingCompanyName =
                salesInvoice.TruckingCompanyCode != null
                    ? (await businessPartnerService.GetByIdAsync(salesInvoice.TruckingCompanyCode))?.CardName
                    : string.Empty;
            salesInvoice.DeliveryCardName =
                salesInvoice.DeliveryCardCode != null
                    ? (await businessPartnerService.GetByIdAsync(salesInvoice.DeliveryCardCode))?.CardName
                    : string.Empty;

            foreach (var item in salesInvoice.Items)
            {
                item.ItemName = (await itemService.GetByIdAsync(item.ItemCode))?.ItemName;

                // CFOP congelado como histórico da linha: mudar o cadastro da natureza
                // depois não pode mudar o documento já emitido. Ausente quando o cadastro
                // fiscal ainda não está completo e o documento veio de romaneio. Com a
                // tributação ativa ele já veio do cálculo (mesma regra, mesmo valor).
                if (!taxActive)
                {
                    item.Cfop = cfopByItem.GetValueOrDefault(item);
                }
            }

            // Numa DEVOLUÇÃO o peso do cabeçalho é a soma das linhas — inclusive na criada à
            // mão pela tela, que não passa pelo SalesInvoiceReturnFactory. Sem isto ela
            // nasceria com o peso que a tela mandou (ou zero) e a confirmação a recusaria, com
            // o campo já travado e sem saída. Ver SalesInvoicesReturnWeightService.
            SalesInvoicesReturnWeightService.Apply(salesInvoice);

            var salesTransactions = new List<Guid>();

            foreach (var salesTransaction in salesInvoice.SalesTransactions)
            {
                salesTransactions.Add(salesTransaction.Key);
            }

            salesInvoice.SalesTransactions.Clear();

            await db.Context.SalesInvoices.AddAsync(salesInvoice);

            // Liberação de entrega de venda selecionada no faturamento (um contrato/liberação
            // por invoice — mesmo produto/veículo). Grava-se a chave nos romaneios para que a
            // liberação consuma o saldo; o recálculo do ShippedQuantity é disparado pelo
            // orquestrador (ShipmentBillingCreateSalesInvoiceService) após o SaveChanges.
            var salesShipmentReleaseKey = salesInvoice.Items
                .FirstOrDefault(i => i.SalesShipmentReleaseKey != null)?.SalesShipmentReleaseKey;

            foreach (var transactionKey in salesTransactions)
            {
                var existingTransaction = await db.Context.StorageTransactions
                    .FirstOrDefaultAsync(x => x.Key == transactionKey) ??
                                          throw new ApplicationException($"Transaction {transactionKey} not found.");

                // Rede de segurança: nunca re-apontar um romaneio já vinculado a outro
                // documento de saída — era assim que a duplicidade deixava a invoice
                // anterior órfã e o saldo do contrato descontado duas vezes. A mensagem
                // amigável vem do ShipmentBillingTransactionGuardService, antes daqui.
                if (existingTransaction.SalesInvoiceKey != null)
                    throw new ApplicationException(
                        $"Romaneio {existingTransaction.Code} já está vinculado ao documento " +
                        $"de saída {existingTransaction.InvoiceNumber}.");

                existingTransaction.InvoiceNumber = salesInvoice.InvoiceNumber;
                existingTransaction.InvoiceQty = existingTransaction.GrossWeight;
                existingTransaction.SalesInvoiceKey = salesInvoice.Key;
                existingTransaction.SalesShipmentReleaseKey = salesShipmentReleaseKey;
                existingTransaction.TransactionStatus = StorageTransactionsStatus.Invoiced;
            }
            
            // Spec 2026-10-19 parte 3: documento que fatura a fatura de armazenagem não passa do saldo dela.
            await StorageInvoiceBillingGuardService.EnsureCanBillAsync(db.Context, salesInvoice);

            if (commitMode == CommitMode.Auto)
                await db.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogError("Error: {message}", e.Message);
            throw new ApplicationException(e.Message, e);
        }
    }

    /// <summary>
    /// CFOP da linha. No documento AVULSO qualquer lacuna do cadastro é erro de negócio e sobe
    /// para a tela — é lá que a natureza produz efeito no contrato, e o usuário escolheu a
    /// natureza sabendo disso.
    ///
    /// No documento nascido de ROMANEIO o cadastro incompleto não pode barrar o registro: o
    /// caminhão já saiu e já pesou. As lacunas reais numa base recém-implantada são a UF da
    /// filial e a UF do parceiro (colunas novas, sem backfill possível) e o CFOP não preenchido
    /// na natureza. Aqui elas viram aviso no log e a linha nasce sem CFOP — metadado fiscal em
    /// branco, saldo do contrato intacto.
    /// </summary>
    /// <param name="sapDecidesCfop">
    /// Complemento e devolução fiscal em SAPB1 (GAC-1226 follow-up 2, conferência no SAP real de 23/12): a base do cliente
    /// guarda o CFOP no CÓDIGO DE IMPOSTO, não na utilização (OUSG sem CFOPOIS/CFOPOOS nas utilizações de complemento).
    /// Só a natureza sem CFOP é tolerada — UF ausente continua erro: a linha nasce sem CFOP, o esboço nunca leva CFOP
    /// (<c>SapSalesComplementDraftBuilder</c>/<c>SapSalesReturnDraftBuilder</c>) e a resposta do esboço grava o que o
    /// SAP decidiu (<c>SapSalesInvoiceDraftService.SendAsync</c>), como no faturamento de romaneio.
    /// </param>
    private async Task<string?> ResolveCfopAsync(
        SalesInvoice salesInvoice, UsageModel usage, bool fromShipmentBilling, bool sapDecidesCfop)
    {
        try
        {
            var cfop = await cfopResolve.ResolveAsync(
                usage.Code, salesInvoice.BranchCode, salesInvoice.CardCode, allowMissingCfop: sapDecidesCfop);
            if (cfop is null)
                logger.LogInformation(
                    "Ajuste fiscal com a natureza {UsageCode} sem CFOP: o SAP decide pelo código de imposto.", usage.Code);
            return cfop;
        }
        catch (DefaultException e) when (fromShipmentBilling)
        {
            logger.LogWarning(
                "Faturamento de romaneio sem CFOP na natureza {UsageCode}: {Message}",
                usage.Code, e.Message);

            return null;
        }
    }
}