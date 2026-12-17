using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SiagroB1.Application.Interfaces;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Infra.Enums;
using SiagroB1.Infra.FiscalStock;

namespace SiagroB1.Application.Services.ShipmentBilling;

/// <summary>
/// Emite o documento de saída contra uma liberação de entrega de venda. Atende os dois
/// caminhos: o novo, por <b>CARGA</b> (com faturamento parcial), e o legado, por romaneios
/// soltos — discriminados por <see cref="SalesInvoice.ShipmentLoadKey"/>.
/// </summary>
/// <remarks>
/// <b>O faturamento NÃO valida saldo de contrato.</b> O caminhão já saiu e já pesou: um
/// NetWeight maior que o saldo da liberação é fato consumado, não decisão a aprovar. Recusar
/// não desfaz a entrega — só impede registrá-la, e empurra o usuário para contornos (foi o que
/// produziu os contratos "AJUSTE DE SALDO" com TotalVolume = 1 absorvendo milhões de kg). O
/// saldo da liberação e o do contrato podem, portanto, ficar NEGATIVOS aqui.
/// <para>
/// O controle é aplicado na saída, não na entrada: liberação com saldo negativo não finaliza
/// (<c>SalesShipmentReleasesCloseService</c>) nem cancela (<c>SalesShipmentReleasesCancelationService</c>),
/// e contrato negativo não encerra (<c>SalesContractsCloseService</c>). O negativo é um estado
/// visível e temporário que obriga a regularização antes de congelar o registro.
/// </para>
/// Continuam valendo os guards que não são de saldo COMERCIAL: duplicidade de romaneio
/// (<c>ShipmentBillingTransactionGuardService</c>, só no caminho legado), status da liberação
/// (<c>SalesShipmentReleaseMovementGuardService</c>) e saldo FÍSICO da carga
/// (<c>ShipmentLoadsBillingGuardService</c>) — este último não é crédito comercial, é o volume
/// que efetivamente saiu no caminhão e não pode ser faturado duas vezes.
/// </remarks>
public class ShipmentBillingCreateSalesInvoiceService(
    IUnitOfWork db,
    SalesInvoicesCreateService salesInvoicesCreateService,
    ShipmentBillingTransactionGuardService transactionGuard,
    SalesShipmentReleaseMovementGuardService movementGuard,
    SalesShipmentReleasesRecalculateShippedService recalcShipped,
    SalesContractsAllocationCreateService allocationCreate,
    ShipmentLoadsBillingGuardService loadGuard,
    ShipmentLoadsRecalculateInvoicedService loadRecalc,
    ShipmentLoadsMovementLogService movementLog,
    ILogger<ShipmentBillingCreateSalesInvoiceService> logger,
    FinancialDocumentsSalesFirmSyncService? salesFirmSync = null,
    FiscalStockPeriodGuard? periodGuard = null,
    IConfiguration? configuration = null,
    SalesInvoiceLoadRemarksService? loadRemarks = null,
    ISalesInvoiceErpDraft? erpDraft = null,
    IFiscalDocumentLiveCheck? liveCheck = null)
{
    private readonly FiscalStockPeriodGuard _periodGuard = periodGuard ?? new FiscalStockPeriodGuard(db);

    /// <param name="sapLink">
    /// Invoice de saída do SAP a espelhar (GAC-1226). Só o fluxo de vínculo passa; o controller público
    /// nunca. Fora do SAPB1 é recusado: o vínculo não existe lá.
    /// </param>
    /// <param name="commitMode">
    /// <see cref="CommitMode.Deferred"/>: quem chama já abriu a transação e decide commit/rollback — é o
    /// vínculo de várias NFs do SAP (GAC-1226 rodada 2), tudo ou nada. Todos os efeitos (alocação, saldo da
    /// liberação, títulos, recálculo da carga, log) continuam aqui, gravados dentro dessa transação; não há
    /// trabalho pós-commit. O faturamento manual usa o padrão (<see cref="CommitMode.Auto"/>).
    /// </param>
    /// <param name="allowLoadExcess">
    /// GAC-1226: só o vínculo de NF do SAP com divergência confirmada passa <c>true</c> — a NF pode passar do
    /// saldo da carga. Pula só o teste de quantidade do guard da carga.
    /// </param>
    public async Task ExecuteAsync(
        SalesInvoice salesInvoice, string username, SapInvoiceLink? sapLink = null,
        CommitMode commitMode = CommitMode.Auto, bool allowLoadExcess = false)
    {
        Validate(salesInvoice);

        var isSapB1 = ErpMode.IsSapB1(configuration);

        if (sapLink is not null && !isSapB1)
            throw new DefaultException("Vínculo com nota fiscal do SAP disponível somente com integração SAP Business One.");

        if (isSapB1 && sapLink is not null)
        {
            // Com vínculo, o documento espelha a NF-e do SAP e o vínculo vence. Sem vínculo, o faturamento
            // manual segue o payload: em SAPB1 o documento nasce sem número e recebe a NF pelo "Informar
            // Nota Fiscal" (GAC-1226 fatia 0).
            salesInvoice.TaxDocumentKind = TaxDocumentKind.Nfe;
            salesInvoice.WithoutTaxDocument = false;
        }
        else if (isSapB1 && salesInvoice.TaxDocumentKind == TaxDocumentKind.Other)
        {
            // A tela só manda o tipo ("Outros / Sem NF"); a flag acompanha. Nfe segue como recebido.
            salesInvoice.WithoutTaxDocument = true;
        }

        var releaseKey = salesInvoice.Items
            .First(i => i.SalesShipmentReleaseKey != null).SalesShipmentReleaseKey!.Value;

        var loadKey = salesInvoice.ShipmentLoadKey;
        var quantity = decimal.Round(
            salesInvoice.Items.Sum(i => i.Quantity), 3, MidpointRounding.ToEven);

        // GAC-1226 §8: antes de emitir outra NF na carga, as notas vivas dela são conferidas no SAP e no add-on. PRIMEIRO,
        // sem nada rastreado nem transação: o cancelamento achado é gravado em escopo próprio, e tudo daqui em diante
        // (carga, guarda, saldo) é lido depois dele. Só o faturamento manual: o vínculo de NF do SAP e o modo Deferred
        // chegam com a transação de quem chama aberta.
        if (loadKey.HasValue && sapLink is null && commitMode == CommitMode.Auto && liveCheck is not null && isSapB1
            && await SapNoteCancellation.IsCoverageOnAsync(db.Context))
            await liveCheck.EnsureAsync(
                await SapNoteCancellation.LiveLoadNoteKeysAsync(db.Context, loadKey.Value), recentOnly: false,
                SapNoteCancellation.BillingRefusal);

        // Com a emissão antecipada ativa, a carga é lida RASTREADA antes da guarda: a RowVersion lida aqui é a que a
        // gravação confere, e uma emissão concorrente gravada entre a guarda e a gravação derruba esta (Review Focus 4).
        // Desligada (ou STANDALONE), a carga é lida onde e como era antes: pelo recálculo, depois do documento.
        ShipmentLoad? load = null;
        var advance = false;
        var advanceActive = false;

        if (loadKey.HasValue)
        {
            advanceActive = await ShipmentLoadAdvanceBilling.IsEnabledAsync(db.Context, configuration);
            if (advanceActive)
                load = await db.Context.ShipmentLoads.FirstOrDefaultAsync(x => x.Key == loadKey.Value);

            // Saldo FÍSICO da carga, decidido sobre o recalculado. Antes de qualquer escrita:
            // uma tentativa recusada não pode deixar efeito no banco. A emissão antecipada (GAC-1226 §7.1) é só do
            // faturamento manual: o vínculo de NF do SAP e o modo Deferred não passam a liberação.
            advance = await loadGuard.EnsureCanBillAsync(
                loadKey.Value, quantity, salesInvoice.TruckingCompanyCode, allowLoadExcess,
                sapLink is null && commitMode == CommitMode.Auto ? releaseKey : null);
        }
        else
        {
            // Bloqueia refaturar romaneio já vinculado a um documento de saída (duplo clique,
            // retentativa após erro, duas abas) — é o que produzia invoice duplicada e saldo
            // de contrato descontado duas vezes. Só o caminho LEGADO manda romaneios no
            // payload; no caminho da carga a invariante equivalente é o guard acima.
            await transactionGuard.EnsureCanBillAsync(
                salesInvoice.SalesTransactions.Select(t => t.Key).ToList());
        }

        // Bloqueia faturar contra liberação finalizada/cancelada/pausada.
        await movementGuard.EnsureCanBillAsync(releaseKey);

        if (advance)
        {
            // Sem romaneio não há pesagem: o peso do documento é o faturado, na unidade da linha, e o veículo é o
            // planejado na carga. A unidade da linha é a da carga (KG no SAPB1).
            salesInvoice.GrossWeight = quantity;
            salesInvoice.NetWeight = quantity;
            salesInvoice.TruckCode = load!.TruckCode;
        }

        // Dados da carga nas observações da nota (GAC-1226 parte B). ANTES da transação: o limite de 5000
        // caracteres recusa sem ter gravado nada, e o texto do contrato entra na frente na criação
        // (contrato | operador | bloco). O vínculo de NF do SAP não passa por aqui: a nota já existe lá.
        if (loadRemarks is not null && sapLink is null)
            await loadRemarks.ApplyAsync(salesInvoice);

        var draftsInErp = erpDraft is not null && sapLink is null && commitMode == CommitMode.Auto;

        try
        {
            // Tudo numa transação só: sem ela o RollbackAsync abaixo era no-op e uma falha
            // depois do primeiro SaveChanges deixava invoice e vínculo gravados, mas com
            // erro na tela — convidando o usuário a refaturar.
            if (commitMode == CommitMode.Auto) await db.BeginTransactionAsync();

            // A linha da carga é a PRIMEIRA gravação da transação, sozinha: o UPDATE confere a RowVersion lida antes da
            // guarda e derruba a segunda de duas emissões simultâneas antes de documento, alocação, saldo e esboço no
            // SAP. No SQL Server ele também prende a linha até o commit: a outra emissão espera e cai aqui.
            if (load is not null)
            {
                load.UpdatedAt = DateTime.Now;
                await db.SaveChangesAsync();
            }

            await salesInvoicesCreateService.ExecuteAsync(salesInvoice, username);

            // DEPOIS da criação, que zera o campo (é do servidor). Grava no SaveChanges do Confirmado, logo abaixo.
            if (advance)
                salesInvoice.IsAdvanceBilling = true;

            // DEPOIS da criação: ela zera os campos do SAP (ResetIssuanceFields) e apaga o CFOP da linha quando
            // a tributação está inativa. O SaveChanges do Confirmado, logo abaixo, grava o vínculo.
            if (sapLink is not null)
                ApplySapLink(salesInvoice, sapLink);

            // Grava Confirmado direto (sem o SalesInvoicesConfirmService): a trava do mês fechado vale aqui também.
            await _periodGuard.EnsureOpenAsync(salesInvoice);

            salesInvoice.InvoiceStatus = InvoiceStatus.Confirmed;
            await db.SaveChangesAsync();

            // Alocação padrão no ledger (item → contrato original, consumindo a liberação)
            // — precisa estar gravada ANTES do recálculo, que agora lê do ledger.
            await allocationCreate.ExecuteForInvoiceAsync(salesInvoice, username);

            // Ledger gravado → baixa o saldo liberado a partir das alocações.
            await recalcShipped.RecalculateAsync(releaseKey);

            // Spec 2026-10-15 (ponto 2): este caminho grava Confirmed direto, sem o SalesInvoicesConfirmService.
            if (salesFirmSync is not null)
            {
                await salesFirmSync.EnqueueSyncAsync(
                    salesInvoice.Items.Where(i => i.Key != null).Select(i => i.Key!.Value).ToList(), username);
                await db.SaveChangesAsync();
            }

            if (loadKey.HasValue)
            {
                // DEPOIS do SaveChanges acima: a projeção SQL do saldo da carga soma as notas
                // vivas, e leria o estado anterior se a nota ainda não estivesse gravada.
                await loadRecalc.RecalculateAsync(loadKey.Value);

                load ??= await db.Context.ShipmentLoads.FirstAsync(x => x.Key == loadKey.Value);

                // GAC-1226 §8: a NF emitida na carga encerra o aviso fiscal dela (nota cancelada no SAP). No mesmo
                // SaveChanges do movimento, dentro da transação: some só se o faturamento gravar.
                if (load.FiscalAlert is not null || load.FiscalAlertAt is not null)
                {
                    load.FiscalAlert = null;
                    load.FiscalAlertAt = null;
                }

                // Cliente e local de entrega no movimento: é o que faz a narrativa do frete
                // registrar PARA ONDE a carga foi em cada faturamento. Numa carga recusada e
                // refaturada, são estas duas linhas — a de antes e a de depois da recusa — que
                // mostram os dois destinos.
                movementLog.Register(
                    loadKey.Value,
                    ShipmentLoadMovementType.Billed,
                    -quantity,
                    load.AvailableQuantity,
                    $"Documento de saída {salesInvoice.InvoiceNumber} emitido: {quantity:N3}.",
                    username,
                    salesInvoice.Key,
                    salesInvoice.InvoiceNumber,
                    ShipmentLoadMovementContext.FromInvoice(salesInvoice));

                await db.SaveChangesAsync();
            }

            // Esboço da nota no SAP (GAC-1226 parte B): por último, imediatamente antes do commit, para que uma
            // recusa do SAP desfaça tudo e para que entre a resposta do SAP e o commit só haja a gravação do
            // esboço no documento e o fechamento do pedido. Só no faturamento manual: com Deferred quem decide o commit é outro, e o
            // vínculo de NF do SAP espelha uma nota que já existe lá.
            if (draftsInErp) await erpDraft!.CreateAsync(salesInvoice, username);

            if (commitMode == CommitMode.Auto) await db.CommitAsync();
        }
        catch (Exception e)
        {
            // Antes do rollback: se o esboço já foi criado e a transação falhou (ex.: no commit), apaga-o no SAP.
            // Melhor esforço, nunca lança; o que sobrar fica para a limpeza de órfãos.
            if (draftsInErp) await erpDraft!.CompensateAsync(salesInvoice, username);
            if (commitMode == CommitMode.Auto) await db.RollbackAsync();
            logger.LogError(e, e.Message);

            // Outra emissão (ou outra mudança) gravou a carga entre a guarda e esta gravação: nada daqui ficou.
            if (advanceActive && IsConcurrencyConflict(e) && load is not null)
                throw new ApplicationException(
                    $"A carga {load.Code} foi alterada por outra operação enquanto o documento era emitido. " +
                    "Nada foi gravado: confira a carga e fature de novo.", e);

            throw new ApplicationException(e.Message, e);
        }
    }

    /// <summary>O conflito chega embrulhado: <c>SalesInvoicesCreateService</c> relança como ApplicationException.</summary>
    private static bool IsConcurrencyConflict(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is DbUpdateConcurrencyException)
                return true;

        return false;
    }

    internal static void ApplySapLink(SalesInvoice salesInvoice, SapInvoiceLink sapLink)
    {
        salesInvoice.SapDocEntry = sapLink.DocEntry;
        salesInvoice.SapDocNum = sapLink.DocNum;
        salesInvoice.SapLinkType = sapLink.LinkType;

        ApplySapFiscalFields(
            salesInvoice, sapLink.TaxDocumentNumber, sapLink.TaxDocumentSeries, sapLink.AccessKey, sapLink.Cfop,
            sapLink.UsageCode, sapLink.UsageName);
    }

    /// <summary>
    /// Número, série, chave, CFOP e natureza da nota do SAP, gravados como espelho. Hoje só a invoice de venda
    /// (<see cref="ApplySapLink"/>) passa por aqui; separado para a futura conciliação fiscal reaproveitar.
    /// </summary>
    internal static void ApplySapFiscalFields(
        SalesInvoice salesInvoice, string taxDocumentNumber, string taxDocumentSeries, string? accessKey,
        string? cfop, int? sapUsageCode, string? sapUsageName)
    {
        salesInvoice.TaxDocumentNumber = taxDocumentNumber;
        salesInvoice.TaxDocumentSeries = taxDocumentSeries;
        salesInvoice.ChaveNFe = accessKey;

        foreach (var item in salesInvoice.Items)
        {
            item.Cfop = cfop ?? item.Cfop; // SAP sem CFOP na linha: fica o resolvido pela natureza.

            // Natureza da linha da invoice do SAP, gravada como espelho (igual ao CFOP). Entra AQUI, depois da
            // criação, e não no item entregue a ela: o guard de natureza recusa a que não tem efeito configurado
            // em USAGE_EFFECTS — o caso normal das naturezas do OUSG — e o vínculo inteiro falharia. O efeito
            // no contrato deste caminho vem da origem do documento (carga), não da natureza.
            if (sapUsageCode is { } usageCode)
            {
                item.UsageCode = usageCode;
                item.UsageName = sapUsageName;
            }
        }
    }

    private static void Validate(SalesInvoice salesInvoice)
    {
        if (salesInvoice.Items.Any(i => i.SalesContractKey == null))
        {
            throw new ApplicationException("Sales Contract Key is empty.");
        }

        if (salesInvoice.Items.All(i => i.SalesShipmentReleaseKey == null))
        {
            throw new ApplicationException("Sales Shipment Release Key is empty.");
        }

        // Exigência do caminho LEGADO apenas: o documento de carga não conhece romaneio,
        // chega neles pela carga. Exigir a coleção nos dois casos travaria o fluxo novo.
        if (salesInvoice.ShipmentLoadKey == null &&
            (salesInvoice.SalesTransactions == null || salesInvoice.SalesTransactions.Count == 0))
        {
            throw new ApplicationException("Sales Transactions is empty.");
        }
    }
}
