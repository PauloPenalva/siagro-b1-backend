using System.Data;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Queries;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseContracts;

public class PurchaseContractsGetAllocationsByContractService(
    IBusinessPartnerService businessPartnerService,
    IDbConnection dbConnection,
    IConfiguration? configuration = null,
    AppDbContext? context = null
    )
{
    // Leitura de exibição: o banco roda READ COMMITTED com RCSI desligado, então sem WITH (NOLOCK) em TODAS as
    // tabelas a aba "Entregas" trava (timeout de 30 s) atrás de qualquer escrita em andamento, mesmo de outro
    // contrato (produção CEAGUI, 14/10/2026). Todo FROM/JOIN novo precisa do hint (há teste que confere).
    private static readonly string SQL = """
        SELECT DISTINCT
            -- Uma linha por alocação: sem a chave, o DISTINCT fundiria duas alocações iguais no mesmo romaneio.
            PA.[Key] AS AllocationKey,
            ST.BranchCode AS BranchCode,
        	B.BranchName AS BranchName,
            ST.Code AS StorageTransactionCode,
            ST.TransactionDate AS StorageTransactionDate,
            CASE
                 WHEN RGEN.ReleaseKey IS NOT NULL THEN N'Devolução'
                 WHEN RCON.[Key] IS NOT NULL THEN N'Reentrega'
        		 WHEN ST.TransactionType = 8 THEN 'Compra'
        		 WHEN ST.TransactionType = 9 THEN 'Dev.Compra'
        		 WHEN ST.TransactionType = 10 THEN 'Compl.Qtd.'
        		 WHEN ST.TransactionType = 16 THEN 'Quebra Descarga'
        		 WHEN ST.TransactionType = 17 THEN 'Sobra Descarga'
        	END AS StorageTransactionTypeName,
        	PC.Code AS ContractNumber,
            -- GAC-1212: o sinal é o do ledger, como no contrato de venda. O que abate o contrato
            -- (Compra, Compl.Qtd., Sobra Descarga) sai positivo; o que devolve saldo (Dev.Compra,
            -- Quebra Descarga) já está gravado negativo e não é mais invertido.
            PA.Volume AS Volume,
            ST.UnitOfMeasureCode AS  UnitOfMeasureCode,
            ST.WarehouseCode AS  WarehouseCode,
            ST.TruckCode AS TruckCode,
            ST.CardCode AS SupplierCode,
            INV.TaxDocumentNumber AS NotaFiscalVenda,
            CASE
                WHEN RGEN.ReleaseKey IS NOT NULL THEN 'LoadRefusal'
                WHEN RCON.[Key] IS NOT NULL THEN 'ReturnRedelivery'
                WHEN ST.TransactionType = 16 THEN 'DischargeLoss'
                WHEN ST.TransactionType = 17 THEN 'DischargeGain'
                WHEN WRR.[Key] IS NOT NULL THEN 'WarehouseLoss'
                ELSE 'Standard'
            END AS Origin,
            WR.Code AS WarehouseReconciliationCode,
            CASE
                WHEN RGEN.ReleaseKey IS NOT NULL AND RLOAD.Code IS NOT NULL THEN N'Carga ' + RLOAD.Code + N' recusada'
                WHEN RGEN.ReleaseKey IS NOT NULL THEN N'Devolução ao armazém'
                WHEN RCON.[Key] IS NOT NULL AND STGEN.Code IS NOT NULL THEN N'Saída da devolução ' + STGEN.Code
                WHEN RCON.[Key] IS NOT NULL THEN N'Saída da devolução ao armazém'
                ELSE WRRS.Description
            END AS ReasonDescription,
            COALESCE(DINV.TaxDocumentNumber, DINV.InvoiceNumber) AS DischargeInvoiceNumber,
            CASE WHEN RGEN.ReleaseKey IS NOT NULL THEN RLOAD.Code ELSE DLOAD.Code END AS DischargeLoadCode,
            -- GAC-1216: carga da entrega. O romaneio de compra não carrega ShipmentLoadKey: a carga é
            -- a da perna de venda da Expedição; na troca de liberação (GAC-1177) a original sai da
            -- carga e o elo é o documento da troca; na quebra/sobra de descarga, a nota conferida.
            -- GAC-1214: na devolução, a carga recusada; na reentrega, a carga do próprio romaneio.
            CASE
                WHEN RGEN.ReleaseKey IS NOT NULL THEN RLOAD.Code
                WHEN RCON.[Key] IS NOT NULL THEN OLOAD.Code
                ELSE COALESCE(SLOAD.Code, CHGLOAD.Code, DLOAD.Code)
            END AS LoadCode,
            ST.[Key] AS StorageTransactionKey,
            ST.ItemCode AS ItemCode,
            ST.NetWeight AS PhysicalQuantity,
            ST.FiscalReconciledAt AS FiscalReconciledAt,
            FIS.FiscalQuantity AS FiscalQuantity,
            FIS.LinkCount AS FiscalLinkCount,
            SPLIT.ContractCount AS ContractCount
        FROM PURCHASE_CONTRACTS_ALLOCATIONS PA WITH (NOLOCK)
        LEFT JOIN STORAGE_TRANSACTIONS ST WITH (NOLOCK)
               ON ST.[Key] = PA.StorageTransactionKey
        LEFT JOIN PURCHASE_CONTRACTS PC WITH (NOLOCK)
               ON PC.[Key] = PA.PurchaseContractKey
        LEFT JOIN SHIPPING_TRANSACTIONS SHT WITH (NOLOCK)
               ON SHT.PurchaseStorageTransactionKey = ST.[Key]
        LEFT JOIN STORAGE_TRANSACTIONS SALES WITH (NOLOCK)
               ON SALES.[Key] = SHT.SalesStorageTransactionKey
        LEFT JOIN BRANCHS B WITH (NOLOCK)
               ON B.Code = ST.BranchCode
        LEFT JOIN SALES_INVOICES INV WITH (NOLOCK)
               ON INV.[Key] = SALES.SalesInvoiceKey
        -- Compra(8) gerada pela aprovação da Conferência de Saldo de Armazém (GAC-1164): a perda é
        -- custo da empresa e consome a liberação, mas o romaneio continua sendo Compra no contrato.
        LEFT JOIN WAREHOUSE_RECONCILIATION_RELEASES WRR WITH (NOLOCK)
               ON WRR.PurchaseStorageTransactionKey = ST.[Key]
        LEFT JOIN WAREHOUSE_RECONCILIATIONS WR WITH (NOLOCK)
               ON WR.[Key] = WRR.WarehouseReconciliationKey
        LEFT JOIN WAREHOUSE_RECONCILIATION_REASONS WRRS WITH (NOLOCK)
               ON WRRS.[Key] = WR.ReasonKey
        -- Troca nota (romaneios 16/17): a nota de venda conferida e a carga que ela faturou.
        LEFT JOIN SALES_INVOICES_ITEMS DITEM WITH (NOLOCK)
               ON DITEM.[Key] = ST.DischargeSalesInvoiceItemKey
        LEFT JOIN SALES_INVOICES DINV WITH (NOLOCK)
               ON DINV.[Key] = DITEM.SalesInvoiceKey
        LEFT JOIN SHIPMENT_LOADS DLOAD WITH (NOLOCK)
               ON DLOAD.[Key] = DINV.ShipmentLoadKey
        -- GAC-1216: carga em que a perna de venda da Expedição foi montada.
        LEFT JOIN SHIPMENT_LOADS SLOAD WITH (NOLOCK)
               ON SLOAD.[Key] = SALES.ShipmentLoadKey
        -- GAC-1216: troca de liberação — a que tirou este romaneio da carga ou a que o gerou.
        LEFT JOIN SHIPPING_RELEASE_CHANGES CHG WITH (NOLOCK)
               ON CHG.[Key] = COALESCE(ST.ReplacedByShippingReleaseChangeKey, ST.ShippingReleaseChangeKey)
        LEFT JOIN SHIPMENT_LOADS CHGLOAD WITH (NOLOCK)
               ON CHGLOAD.[Key] = CHG.ShipmentLoadKey
        -- GAC-1214: alocações derivadas da liberação de devolução (Origin = 2, SalesReturn).
        -- Reentrega: o romaneio 7/13/12 consome a liberação do contrato desta linha.
        LEFT JOIN SHIPMENT_RELEASES RCON WITH (NOLOCK)
               ON RCON.[Key] = ST.ShipmentReleaseKey
              AND RCON.Origin = 2
              AND RCON.PurchaseContractKey = PA.PurchaseContractKey
              AND ST.TransactionType IN (7, 12, 13)
        LEFT JOIN STORAGE_TRANSACTIONS STGEN WITH (NOLOCK)
               ON STGEN.[Key] = RCON.GeneratedByStorageTransactionKey
        LEFT JOIN SHIPMENT_LOADS OLOAD WITH (NOLOCK)
               ON OLOAD.[Key] = ST.ShipmentLoadKey
        -- Devolução: o romaneio 12 gerou liberação de devolução NESTE contrato. TOP 1 filtrado pelo
        -- contrato da linha: o gerador pode ter liberações em vários contratos (e mais de uma no mesmo),
        -- e um JOIN direto duplicaria ou cruzaria as linhas.
        OUTER APPLY (
            SELECT TOP 1 RG.[Key] AS ReleaseKey
            FROM SHIPMENT_RELEASES RG WITH (NOLOCK)
            WHERE RG.GeneratedByStorageTransactionKey = ST.[Key]
              AND RG.Origin = 2
              AND RG.PurchaseContractKey = PA.PurchaseContractKey
        ) RGEN
        LEFT JOIN SHIPMENT_LOADS RLOAD WITH (NOLOCK)
               ON RLOAD.[Key] = ST.RefusedFromShipmentLoadKey
              AND RGEN.ReleaseKey IS NOT NULL
        -- Conciliação fiscal (spec 2026-10-13 §7): NFs do fornecedor vinculadas ao romaneio (NF cancelada não conta).
        -- ⚠️ Sem STRING_AGG aqui: dentro deste SELECT DISTINCT com 11 LEFT JOINs ele levou o plano de 0,3 s a mais de
        -- 40 s (CEAGUI, 13/10/2026). Os números das NFs vêm de LinksSql, uma consulta à parte.
        OUTER APPLY (
            SELECT SUM(PFR.Quantity) AS FiscalQuantity,
                   COUNT(*) AS LinkCount
            FROM PURCHASE_FISCAL_RECONCILIATIONS PFR WITH (NOLOCK)
            JOIN PURCHASE_INVOICES_ITEMS PII WITH (NOLOCK) ON PII.[Key] = PFR.PurchaseInvoiceItemKey
            JOIN PURCHASE_INVOICES PI WITH (NOLOCK) ON PI.[Key] = PII.PurchaseInvoiceKey
            WHERE PFR.StorageTransactionKey = ST.[Key] AND PI.InvoiceStatus <> 2
        ) FIS
        OUTER APPLY (
            SELECT COUNT(DISTINCT PA2.PurchaseContractKey) AS ContractCount
            FROM PURCHASE_CONTRACTS_ALLOCATIONS PA2 WITH (NOLOCK)
            WHERE PA2.StorageTransactionKey = ST.[Key]
        ) SPLIT
        WHERE PA.PurchaseContractKey = @purchaseContractKey
        """;
    
    /// <summary>NFs do fornecedor vinculadas aos romaneios do contrato (NF cancelada não conta).</summary>
    private static readonly string LinksSql = """
        SELECT DISTINCT PFR.StorageTransactionKey AS StorageTransactionKey,
               PI.TaxDocumentNumber AS TaxDocumentNumber,
               PI.TaxDocumentSeries AS TaxDocumentSeries,
               PI.InvoiceNumber AS InvoiceNumber
        FROM PURCHASE_FISCAL_RECONCILIATIONS PFR WITH (NOLOCK)
        JOIN PURCHASE_INVOICES_ITEMS PII WITH (NOLOCK) ON PII.[Key] = PFR.PurchaseInvoiceItemKey
        JOIN PURCHASE_INVOICES PI WITH (NOLOCK) ON PI.[Key] = PII.PurchaseInvoiceKey
        JOIN PURCHASE_CONTRACTS_ALLOCATIONS PA WITH (NOLOCK) ON PA.StorageTransactionKey = PFR.StorageTransactionKey
        WHERE PA.PurchaseContractKey = @purchaseContractKey AND PI.InvoiceStatus <> 2
        """;

    /// <summary>
    /// GAC-1226 A1: o bloco do fiscal de <see cref="SQL"/> como está lá, para a variante da cobertura trocá-lo (a consulta
    /// principal fica, byte a byte, como era).
    /// </summary>
    private static readonly string LegacyFiscalApply = """
        OUTER APPLY (
            SELECT SUM(PFR.Quantity) AS FiscalQuantity,
                   COUNT(*) AS LinkCount
            FROM PURCHASE_FISCAL_RECONCILIATIONS PFR WITH (NOLOCK)
            JOIN PURCHASE_INVOICES_ITEMS PII WITH (NOLOCK) ON PII.[Key] = PFR.PurchaseInvoiceItemKey
            JOIN PURCHASE_INVOICES PI WITH (NOLOCK) ON PI.[Key] = PII.PurchaseInvoiceKey
            WHERE PFR.StorageTransactionKey = ST.[Key] AND PI.InvoiceStatus <> 2
        ) FIS
        """;

    /// <summary>
    /// GAC-1226 A1, cobertura de compra ligada: o fiscal é o dos vínculos de compra vivos (Side = 1, Status ≠ 2) do romaneio
    /// NO CONTRATO DA LINHA, só os que cobrem entrega (Kind = 0, <c>PurchaseCoverageRules.DeliveryCoverageKind</c>: a NF mãe de
    /// entrega futura fica fora). NF cancelada não precisa de filtro: o vínculo dela é estornado (Status = 2).
    /// </summary>
    private static readonly string CoverageFiscalApply = """
        OUTER APPLY (
            SELECT SUM(FCL.Quantity) AS FiscalQuantity,
                   COUNT(*) AS LinkCount
            FROM FISCAL_COVERAGE_LINKS FCL WITH (NOLOCK)
            WHERE FCL.StorageTransactionKey = ST.[Key]
              AND FCL.Side = 1 AND FCL.Status <> 2 AND FCL.PurchaseContractKey = PA.PurchaseContractKey
              AND FCL.Kind = 0
        ) FIS
        """;

    /// <summary>GAC-1226 A1: <see cref="SQL"/> com o fiscal pelos vínculos de compra (cobertura de compra ligada).</summary>
    private static readonly string CoverageSql = SQL.Contains(LegacyFiscalApply, StringComparison.Ordinal)
        ? SQL.Replace(LegacyFiscalApply, CoverageFiscalApply, StringComparison.Ordinal)
        : throw new InvalidOperationException("Bloco do fiscal da aba Entregas não encontrado na consulta principal.");

    /// <summary>
    /// GAC-1226 A1, cobertura de compra ligada: NFs dos vínculos de compra vivos COM romaneio do contrato (o vínculo só de
    /// contrato não tem romaneio e não entra na coluna).
    /// </summary>
    private static readonly string CoverageLinksSql = """
        SELECT DISTINCT FCL.StorageTransactionKey AS StorageTransactionKey,
               PI.TaxDocumentNumber AS TaxDocumentNumber,
               PI.TaxDocumentSeries AS TaxDocumentSeries,
               PI.InvoiceNumber AS InvoiceNumber
        FROM FISCAL_COVERAGE_LINKS FCL WITH (NOLOCK)
        JOIN PURCHASE_INVOICES_ITEMS PII WITH (NOLOCK) ON PII.[Key] = FCL.PurchaseInvoiceItemKey
        JOIN PURCHASE_INVOICES PI WITH (NOLOCK) ON PI.[Key] = PII.PurchaseInvoiceKey
        WHERE FCL.Side = 1 AND FCL.Status <> 2 AND FCL.PurchaseContractKey = @purchaseContractKey
          AND FCL.StorageTransactionKey IS NOT NULL AND FCL.Kind = 0
        """;

    /// <summary>
    /// GAC-1233: romaneios que consomem liberações de TRANSBORDO do contrato (Origin = 3). Eles não debitam
    /// o contrato — o volume já foi baixado pela Compra(8) na saída do fornecedor — e por isso não têm linha
    /// no ledger; sem esta consulta somem da aba e a conferência com o armazém não fecha. São linhas só de
    /// exibição: Volume ZERO, para a soma da coluna continuar igual ao alocado (o peso vai no Motivo).
    /// Tipos 7/12/13 e status ≠ cancelado (2): os mesmos que ShipmentReleasesRecalculateShippedService conta
    /// no embarcado da liberação. O NOT EXISTS evita duplicar um romaneio que já tenha alocação no contrato.
    /// Consulta à parte, e não UNION na principal, para não mexer no plano dela (ver o aviso do STRING_AGG).
    /// </summary>
    private static readonly string TransshipmentExitsSql = """
        SELECT
            ST.BranchCode AS BranchCode,
            B.BranchName AS BranchName,
            ST.Code AS StorageTransactionCode,
            ST.TransactionDate AS StorageTransactionDate,
            CASE
                WHEN ST.TransactionType = 12 THEN N'Dev. transbordo'
                WHEN ST.TransactionType = 13 THEN N'Perda transbordo'
                ELSE N'Saída transbordo'
            END AS StorageTransactionTypeName,
            PC.Code AS ContractNumber,
            CAST(0 AS decimal(18,3)) AS Volume,
            ST.UnitOfMeasureCode AS UnitOfMeasureCode,
            ST.WarehouseCode AS WarehouseCode,
            ST.TruckCode AS TruckCode,
            ST.CardCode AS SupplierCode,
            INV.TaxDocumentNumber AS NotaFiscalVenda,
            'TransshipmentExit' AS Origin,
            SLOAD.Code AS LoadCode,
            ST.[Key] AS StorageTransactionKey,
            ST.ItemCode AS ItemCode,
            ST.TransactionType AS TransactionType,
            ST.NetWeight AS NetWeight,
            STGEN.Code AS GeneratorCode
        FROM STORAGE_TRANSACTIONS ST WITH (NOLOCK)
        JOIN SHIPMENT_RELEASES SR WITH (NOLOCK)
               ON SR.[Key] = ST.ShipmentReleaseKey
        LEFT JOIN PURCHASE_CONTRACTS PC WITH (NOLOCK)
               ON PC.[Key] = SR.PurchaseContractKey
        LEFT JOIN BRANCHS B WITH (NOLOCK)
               ON B.Code = ST.BranchCode
        LEFT JOIN SHIPMENT_LOADS SLOAD WITH (NOLOCK)
               ON SLOAD.[Key] = ST.ShipmentLoadKey
        LEFT JOIN SALES_INVOICES INV WITH (NOLOCK)
               ON INV.[Key] = ST.SalesInvoiceKey
        LEFT JOIN STORAGE_TRANSACTIONS STGEN WITH (NOLOCK)
               ON STGEN.[Key] = SR.GeneratedByStorageTransactionKey
        WHERE SR.PurchaseContractKey = @purchaseContractKey
          AND SR.Origin = 3
          AND ST.TransactionType IN (7, 12, 13)
          AND ST.TransactionStatus <> 2
          AND NOT EXISTS (
                SELECT 1
                FROM PURCHASE_CONTRACTS_ALLOCATIONS PA WITH (NOLOCK)
                WHERE PA.StorageTransactionKey = ST.[Key]
                  AND PA.PurchaseContractKey = SR.PurchaseContractKey
          )
        """;

    /// <summary>
    /// GAC-1233: romaneio(s) de COMPRA que baixaram o contrato pelo volume de cada saída de transbordo — a
    /// trilha da mercadoria. Caminho: liberação -> romaneio que a gerou (entrada do transbordo ou saída do
    /// lote) -> transbordo -> carga -> perna de venda que ainda está na carga -> par de compra da Expedição.
    /// O filtro pela alocação NESTE contrato é o que separa as compras quando a carga leva mais de um contrato.
    /// Pode vir mais de uma compra (carga com dois romaneios do mesmo contrato) ou nenhuma (perna de venda
    /// tirada da carga por troca de liberação): a coluna mostra o que houver.
    /// </summary>
    private static readonly string TransshipmentOriginPurchasesSql = """
        SELECT DISTINCT
            ST.[Key] AS StorageTransactionKey,
            P.[Key] AS PurchaseKey,
            P.Code AS PurchaseCode
        FROM STORAGE_TRANSACTIONS ST WITH (NOLOCK)
        JOIN SHIPMENT_RELEASES SR WITH (NOLOCK)
               ON SR.[Key] = ST.ShipmentReleaseKey
        JOIN SHIPMENT_LOAD_TRANSSHIPMENTS T WITH (NOLOCK)
               ON SR.GeneratedByStorageTransactionKey IN (T.EntryStorageTransactionKey, T.LotExitStorageTransactionKey)
        JOIN STORAGE_TRANSACTIONS S WITH (NOLOCK)
               ON S.ShipmentLoadKey = T.ShipmentLoadKey
              AND S.TransactionStatus <> 2
        JOIN SHIPPING_TRANSACTIONS SHT WITH (NOLOCK)
               ON SHT.SalesStorageTransactionKey = S.[Key]
        JOIN STORAGE_TRANSACTIONS P WITH (NOLOCK)
               ON P.[Key] = SHT.PurchaseStorageTransactionKey
              AND P.TransactionStatus <> 2
        JOIN PURCHASE_CONTRACTS_ALLOCATIONS PA WITH (NOLOCK)
               ON PA.StorageTransactionKey = P.[Key]
              AND PA.PurchaseContractKey = SR.PurchaseContractKey
        WHERE SR.PurchaseContractKey = @purchaseContractKey
          AND SR.Origin = 3
          AND ST.TransactionType IN (7, 12, 13)
          AND ST.TransactionStatus <> 2
        """;

    /// <summary>
    /// GAC-1233: junta as compras de origem por romaneio de saída em dois textos paralelos (chaves e códigos
    /// separados por vírgula, na mesma ordem — a do código). Textos, e não uma lista aninhada, para o DTO
    /// continuar plano: ele é tipo de retorno no EDM do OData.
    /// </summary>
    public static IReadOnlyDictionary<Guid, (string Keys, string Codes)> GroupOriginPurchases(
        IEnumerable<(Guid StorageTransactionKey, Guid PurchaseKey, string? PurchaseCode)> rows) =>
        rows.GroupBy(r => r.StorageTransactionKey)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var purchases = g
                        .GroupBy(r => r.PurchaseKey)
                        .Select(p => p.First())
                        .OrderBy(r => r.PurchaseCode, StringComparer.Ordinal)
                        .ToList();

                    return (string.Join(",", purchases.Select(r => r.PurchaseKey)),
                            string.Join(",", purchases.Select(r => r.PurchaseCode ?? string.Empty)));
                });

    private static readonly System.Globalization.CultureInfo PtBr = new("pt-BR");

    /// <summary>
    /// GAC-1233: Motivo da linha informativa da saída de transbordo — o romaneio de entrada que gerou a
    /// liberação e o peso do romaneio, que não aparece na coluna Quantidade (lá a linha vale zero).
    /// </summary>
    public static string TransshipmentExitReason(
        int transactionType, string? generatorCode, decimal netWeight, string? unitOfMeasureCode)
    {
        var prefix = transactionType switch
        {
            12 => "Devolução ao transbordo",
            13 => "Perda no transbordo",
            _ => "Saída do transbordo",
        };
        var generator = string.IsNullOrWhiteSpace(generatorCode) ? string.Empty : " " + generatorCode.Trim();
        var unit = string.IsNullOrWhiteSpace(unitOfMeasureCode) ? string.Empty : " " + unitOfMeasureCode.Trim();

        return $"{prefix}{generator} — {netWeight.ToString("#,##0.###", PtBr)}{unit}";
    }

    /// <summary>GAC-1226 A1: variante das consultas do fiscal pela chave da cobertura de compra (nula = desligada).</summary>
    public static (string Main, string Links) Queries(PurchaseCoverageSettings? coverage) =>
        coverage is null ? (SQL, LinksSql) : (CoverageSql, CoverageLinksSql);

    public async Task<ICollection<PurchaseContractAllocationsByContractDto>> ExecuteAsync(Guid purchaseContractKey)
    {
        var allocations = new List<PurchaseContractAllocationsByContractDto>();

        // GAC-1226 A1: STANDALONE (ou sem configuração) a chave conta como desligada, sem consulta. Em SAPB1 o contexto é
        // obrigatório (revisão final): sem ele a chave daria "desligada" em silêncio e a aba mostraria a conciliação antiga.
        if (context is null && ErpMode.IsSapB1(configuration))
            throw new InvalidOperationException(
                "Aba Entregas em SAPB1 sem o AppDbContext para ler a cobertura fiscal de compra: erro de montagem.");
        var (mainSql, linksSql) = Queries(context is null ? null : await PurchaseCoverageSettings.TryReadAsync(context, configuration));

        var contractAllocations = 
            dbConnection.Query(mainSql,  new { purchaseContractKey })
            .ToList();

        var invoiceNumbers = dbConnection.Query(linksSql, new { purchaseContractKey })
            .GroupBy(l => (Guid)l.StorageTransactionKey)
            .ToDictionary(
                g => g.Key,
                g => string.Join(", ", g.Select(l => PurchaseFiscalReconciliationRules.TaxDocument(
                        (string?)l.TaxDocumentNumber, (string?)l.TaxDocumentSeries, (string?)l.InvoiceNumber))
                    .Distinct().Order(StringComparer.Ordinal)));

        foreach (var allocation in contractAllocations)
        {
            var supplierName = await GetSupplierName(allocation.CardCode);
            var warehouseName = await GetSupplierName(allocation.WarehouseCode);
            var fiscalColumns = BuildFiscalColumns(
                (string?)allocation.Origin,
                (decimal?)allocation.PhysicalQuantity ?? 0m,
                (decimal?)allocation.FiscalQuantity ?? 0m,
                ((int?)allocation.FiscalLinkCount ?? 0) > 0,
                allocation.FiscalReconciledAt != null,
                allocation.StorageTransactionKey is Guid txKey ? invoiceNumbers.GetValueOrDefault(txKey) : null,
                ((int?)allocation.ContractCount ?? 0) > 1);

            allocations.Add(new PurchaseContractAllocationsByContractDto
            {
                BranchCode = allocation.BranchCode,
                BranchName = allocation.BranchName,
                StorageTransactionCode = allocation.StorageTransactionCode,
                StorageTransactionDate = allocation.StorageTransactionDate,
                StorageTransactionTypeName = allocation.StorageTransactionTypeName,
                ContractNumber = allocation.ContractNumber,
                Volume = allocation.Volume,
                UnitOfMeasureCode = allocation.UnitOfMeasureCode,
                WarehouseCode = allocation.WarehouseCode,
                WarehouseName = warehouseName,
                TruckCode = allocation.TruckCode,
                SupplierCode = allocation.SupplierCode,
                SupplierName = supplierName,
                NotaFiscalVenda = allocation.NotaFiscalVenda,
                Origin = allocation.Origin,
                WarehouseReconciliationCode = allocation.WarehouseReconciliationCode,
                ReasonDescription = allocation.ReasonDescription,
                DischargeInvoiceNumber = allocation.DischargeInvoiceNumber,
                DischargeLoadCode = allocation.DischargeLoadCode,
                LoadCode = allocation.LoadCode,
                StorageTransactionKey = (Guid?)allocation.StorageTransactionKey,
                ItemCode = (string?)allocation.ItemCode,
                SupplierInvoiceNumbers = fiscalColumns.SupplierInvoiceNumbers,
                PhysicalQuantity = fiscalColumns.PhysicalQuantity,
                FiscalQuantity = fiscalColumns.FiscalQuantity,
                FiscalDifference = fiscalColumns.FiscalDifference,
                FiscalStatus = fiscalColumns.FiscalStatus,
                IsSplitAcrossContracts = fiscalColumns.IsSplitAcrossContracts,
            });
        }

        // GAC-1233: saídas por liberação de transbordo — linhas informativas, fora do ledger.
        var originPurchases = GroupOriginPurchases(
            dbConnection.Query(TransshipmentOriginPurchasesSql, new { purchaseContractKey })
                .Select(r => ((Guid)r.StorageTransactionKey, (Guid)r.PurchaseKey, (string?)r.PurchaseCode)));

        foreach (var exit in dbConnection.Query(TransshipmentExitsSql, new { purchaseContractKey }).ToList())
        {
            var fiscalColumns = BuildFiscalColumns((string?)exit.Origin, 0m, 0m, false, false, null, false);
            var origin = originPurchases.GetValueOrDefault((Guid)exit.StorageTransactionKey);

            allocations.Add(new PurchaseContractAllocationsByContractDto
            {
                BranchCode = exit.BranchCode,
                BranchName = exit.BranchName,
                StorageTransactionCode = exit.StorageTransactionCode,
                StorageTransactionDate = exit.StorageTransactionDate,
                StorageTransactionTypeName = exit.StorageTransactionTypeName,
                ContractNumber = exit.ContractNumber,
                Volume = exit.Volume,
                UnitOfMeasureCode = exit.UnitOfMeasureCode,
                WarehouseCode = exit.WarehouseCode,
                WarehouseName = await GetSupplierName((string?)exit.WarehouseCode),
                TruckCode = exit.TruckCode,
                SupplierCode = exit.SupplierCode,
                SupplierName = await GetSupplierName((string?)exit.SupplierCode),
                NotaFiscalVenda = exit.NotaFiscalVenda,
                Origin = exit.Origin,
                ReasonDescription = TransshipmentExitReason(
                    Convert.ToInt32((object)exit.TransactionType), (string?)exit.GeneratorCode,
                    (decimal?)exit.NetWeight ?? 0m, (string?)exit.UnitOfMeasureCode),
                LoadCode = exit.LoadCode,
                StorageTransactionKey = (Guid?)exit.StorageTransactionKey,
                ItemCode = (string?)exit.ItemCode,
                OriginPurchaseKeys = string.IsNullOrEmpty(origin.Keys) ? null : origin.Keys,
                OriginPurchaseCodes = string.IsNullOrEmpty(origin.Codes) ? null : origin.Codes,
                SupplierInvoiceNumbers = fiscalColumns.SupplierInvoiceNumbers,
                PhysicalQuantity = fiscalColumns.PhysicalQuantity,
                FiscalQuantity = fiscalColumns.FiscalQuantity,
                FiscalDifference = fiscalColumns.FiscalDifference,
                FiscalStatus = fiscalColumns.FiscalStatus,
                IsSplitAcrossContracts = fiscalColumns.IsSplitAcrossContracts,
            });
        }

        return allocations
            .OrderBy(a => a.StorageTransactionDate)
            .ThenBy(a => a.StorageTransactionCode, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Colunas da conciliação fiscal de uma linha da aba "Entregas".</summary>
    public sealed record FiscalColumns(
        decimal PhysicalQuantity,
        decimal FiscalQuantity,
        decimal FiscalDifference,
        string? FiscalStatus,
        string? SupplierInvoiceNumbers,
        bool IsSplitAcrossContracts);

    /// <summary>
    /// GAC-1214: devolução (LoadRefusal) e reentrega (ReturnRedelivery) não são compra do fornecedor e não têm
    /// conciliação fiscal: tudo zerado/nulo, senão a tela mostraria fiscal 0 e uma "diferença" igual ao peso
    /// do romaneio, como se faltasse a NF do fornecedor. As demais linhas seguem a regra de sempre.
    /// </summary>
    public static FiscalColumns BuildFiscalColumns(
        string? origin, decimal physical, decimal fiscal, bool hasFiscalLink, bool fiscalReconciled,
        string? supplierInvoiceNumbers, bool isSplitAcrossContracts)
    {
        if (origin is "LoadRefusal" or "ReturnRedelivery" or "TransshipmentExit")
            return new FiscalColumns(0m, 0m, 0m, null, null, false);

        return new FiscalColumns(
            physical,
            fiscal,
            fiscal - physical,
            PurchaseFiscalReconciliationRules.StatusName(
                PurchaseFiscalReconciliationRules.Status(physical, fiscal, hasFiscalLink, fiscalReconciled)),
            supplierInvoiceNumbers,
            isSplitAcrossContracts);
    }

    private async Task<string?> GetSupplierName(string? cardCode)
    {
        var model = await businessPartnerService.GetByIdAsync(cardCode);
        return model?.CardName;
    }
}