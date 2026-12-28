using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.Market;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Infra.Context;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    /// <summary>Índice único do DocEntry do SAP no documento de saída que não é devolução marcada (nota de saída, OINV).</summary>
    public const string SalesInvoiceSapDocEntryIndexName = "IX_SALES_INVOICES_SapDocEntry";

    /// <summary>Índice único do DocEntry do SAP na devolução marcada para nota (nota de crédito, ORIN).</summary>
    public const string SalesReturnSapDocEntryIndexName = "IX_SALES_INVOICES_SapDocEntry_Return";

    /// <summary>Índice único do DocEntry da nota de entrada do SAP (OPCH) no Documento de Entrada vivo (GAC-1226 fatia 3).</summary>
    public const string PurchaseInvoiceSapDocEntryIndexName = "IX_PURCHASE_INVOICES_SapDocEntry";

    /// <summary>Índice único do DocEntry da devolução de compra do SAP (ORPC) no Documento de Entrada marcado para nota (GAC-1226 fatia 5).</summary>
    public const string PurchaseReturnSapDocEntryIndexName = "IX_PURCHASE_INVOICES_SapDocEntry_Return";

    public DbSet<State> States { get; set; }
    public DbSet<Branch> Branchs { get; set; }
    public DbSet<UnitOfMeasure> UnitsOfMeasure { get; set; }
    public DbSet<ProcessingService> WhareHouseServices { get; set; }
    public DbSet<QualityAttrib> QualityAttribs { get; set; }
    public DbSet<ProcessingCost> ProcessingCosts { get; set; }
    public DbSet<ProcessingCostDryingParameter> ProcessingCostDryingParameters { get; set; }
    public DbSet<ProcessingCostDryingDetail> ProcessingCostDryingDetails { get; set; }
    public DbSet<ProcessingCostQualityParameter> ProcessingCostQualityParameters { get; set; }
    public DbSet<ProcessingCostServiceDetail> ProcessingCostServiceDetails { get; set; }
    public DbSet<Warehouse> Warehouses { get; set; }
    public DbSet<HarvestSeason> HarvestSeasons { get; set; }
    public DbSet<TruckDriver> TruckDrivers { get; set; }
    public DbSet<Truck> Trucks { get; set; }
    public DbSet<TruckCombination> TruckCombinations { get; set; }
    public DbSet<TruckCombinationTrailer> TruckCombinationTrailers { get; set; }
    public DbSet<BranchTransportSettings> BranchTransportSettings { get; set; }
    public DbSet<BranchCteSettings> BranchCteSettings { get; set; }
    public DbSet<BranchCteSeries> BranchCteSeries { get; set; }
    public DbSet<BranchMdfeSettings> BranchMdfeSettings { get; set; }
    public DbSet<BranchMdfeSeries> BranchMdfeSeries { get; set; }
    public DbSet<TransportDocument> TransportDocuments { get; set; }
    public DbSet<FreightOrder> FreightOrders { get; set; }
    public DbSet<FreightInvoice> FreightInvoices { get; set; }
    public DbSet<FreightInvoiceItem> FreightInvoiceItems { get; set; }
    public DbSet<TransportManifest> TransportManifests { get; set; }
    public DbSet<TransportManifestCte> TransportManifestCtes { get; set; }
    public DbSet<TransportManifestLoadingCity> TransportManifestLoadingCities { get; set; }
    public DbSet<TransportManifestRouteUf> TransportManifestRouteUfs { get; set; }
    public DbSet<TransportManifestVehicle> TransportManifestVehicles { get; set; }
    public DbSet<TransportManifestDriver> TransportManifestDrivers { get; set; }
    public DbSet<TransportManifestContractor> TransportManifestContractors { get; set; }
    public DbSet<TransportManifestPayment> TransportManifestPayments { get; set; }
    public DbSet<TransportManifestPaymentComponent> TransportManifestPaymentComponents { get; set; }
    public DbSet<TransportManifestPaymentInstallment> TransportManifestPaymentInstallments { get; set; }
    public DbSet<TransportManifestSeal> TransportManifestSeals { get; set; }
    public DbSet<TransportManifestXml> TransportManifestXmls { get; set; }
    public DbSet<TransportManifestEvent> TransportManifestEvents { get; set; }
    public DbSet<TransportDocumentParty> TransportDocumentParties { get; set; }
    public DbSet<TransportDocumentNfeKey> TransportDocumentNfeKeys { get; set; }
    public DbSet<TransportDocumentQuantity> TransportDocumentQuantities { get; set; }
    public DbSet<TransportDocumentComponent> TransportDocumentComponents { get; set; }
    public DbSet<TransportDocumentXml> TransportDocumentXmls { get; set; }
    public DbSet<TransportDocumentCorrection> TransportDocumentCorrections { get; set; }
    public DbSet<TransportDocumentEndorsement> TransportDocumentEndorsements { get; set; }
    public DbSet<CteNumberToVoid> CteNumbersToVoid { get; set; }
    public DbSet<WeighingTicket> WeighingTickets { get; set; }
    public DbSet<QualityInspection> QualityInspections { get; set; }
    public DbSet<PurchaseContract> PurchaseContracts { get; set; }
    public DbSet<PurchaseContractPriceFixation> PurchaseContractsPriceFixations { get; set; }
    public DbSet<PurchaseContractWashout> PurchaseContractsWashouts { get; set; }
    public DbSet<PurchaseContractTax> PurchaseContractsTaxes { get; set; }
    public DbSet<PurchaseContractBroker> PurchaseContractsBrokers { get; set; }
    public DbSet<PurchaseContractQualityParameter> PurchaseContractsQualityParameters { get; set; }
    public DbSet<PurchaseContractAllocation> PurchaseContractsAllocations { get; set; }
    public DbSet<PurchaseContractChangeLog> PurchaseContractsChangeLogs { get; set; }
    public DbSet<PurchaseContractComment> PurchaseContractsComments { get; set; }
    public DbSet<PurchaseContractPaymentRelease> PurchaseContractsPaymentReleases { get; set; }
    public DbSet<PurchaseContractPaymentReleaseHistory> PurchaseContractsPaymentReleaseHistory { get; set; }
    public DbSet<SalesContractAllocation> SalesContractsAllocations { get; set; }
    public DbSet<Tax> Taxes { get; set; }
    public DbSet<ShipmentRelease> ShipmentReleases { get; set; }
    public DbSet<SalesShipmentRelease> SalesShipmentReleases { get; set; }
    public DbSet<StorageAddress> StorageAddresses { get; set; }
    public DbSet<StorageTransaction> StorageTransactions { get; set; }
    public DbSet<StorageTransactionLoadLink> StorageTransactionLoadLinks { get; set; }
    public DbSet<SalesInvoiceListRow> SalesInvoiceListRows { get; set; }
    public DbSet<StorageTransactionQualityInspection> StorageTransactionQualityInspections { get; set; }
    public DbSet<LogisticRegion> LogisticRegions { get; set; }
    public DbSet<CostCenter> CostCenters { get; set; }
    public DbSet<AccountingItem> AccountingItems { get; set; }
    public DbSet<DistributionRule> DistributionRules { get; set; }
    public DbSet<DistributionRuleVersion> DistributionRuleVersions { get; set; }
    public DbSet<DistributionRuleLine> DistributionRuleLines { get; set; }
    public DbSet<LedgerAccount> LedgerAccounts { get; set; }
    public DbSet<Usage> Usages { get; set; }
    public DbSet<UsageEffect> UsageEffects { get; set; }
    public DbSet<IbsCbsRate> IbsCbsRates { get; set; }
    public DbSet<RuralContributionRate> RuralContributionRates { get; set; }
    public DbSet<Municipality> Municipalities { get; set; }
    public DbSet<Country> Countries { get; set; }
    public DbSet<PaymentCondition> PaymentConditions { get; set; }
    public DbSet<WithholdingTaxSetting> WithholdingTaxSettings { get; set; }
    public DbSet<IcmsStateSetting> IcmsStateSettings { get; set; }
    public DbSet<IcmsItemStateRate> IcmsItemStateRates { get; set; }
    public DbSet<BranchNfeSettings> BranchNfeSettings { get; set; }
    public DbSet<BranchNfeSeries> BranchNfeSeries { get; set; }
    public DbSet<ReceivedDfe> ReceivedDfes { get; set; }
    public DbSet<BranchDfeSyncState> BranchDfeSyncStates { get; set; }
    public DbSet<SapReceivedDocumentSyncState> SapReceivedDocumentSyncStates { get; set; }
    public DbSet<SapAddonCompany> SapAddonCompanies { get; set; }
    public DbSet<EmailSettings> EmailSettings { get; set; }
    public DbSet<SapIntegrationSettings> SapIntegrationSettings { get; set; }
    public DbSet<MarketInstrument> MarketInstruments { get; set; }
    public DbSet<MarketQuote> MarketQuotes { get; set; }
    public DbSet<MarketDailyClose> MarketDailyCloses { get; set; }
    public DbSet<CmaSettings> CmaSettings { get; set; }
    public DbSet<MarketDestination> MarketDestinations { get; set; }
    public DbSet<MarketFreightRate> MarketFreightRates { get; set; }
    public DbSet<MarketPriceTable> MarketPriceTables { get; set; }
    public DbSet<MarketPriceTableLine> MarketPriceTableLines { get; set; }
    public DbSet<MarketTradingSettings> MarketTradingSettings { get; set; }
    public DbSet<MarketTradeTicket> MarketTradeTickets { get; set; }
    public DbSet<MarketCounterparty> MarketCounterparties { get; set; }
    public DbSet<MarketCounterpartyAccount> MarketCounterpartyAccounts { get; set; }
    public DbSet<MarketFuturesTrade> MarketFuturesTrades { get; set; }
    public DbSet<MarketFuturesMatch> MarketFuturesMatches { get; set; }
    public DbSet<MarketFxHedge> MarketFxHedges { get; set; }
    public DbSet<MarketEfp> MarketEfps { get; set; }
    public DbSet<MarketBrokerStatement> MarketBrokerStatements { get; set; }
    public DbSet<MarketCommodity> MarketCommodities { get; set; }
    public DbSet<MarketCommodityItem> MarketCommodityItems { get; set; }
    public DbSet<MarketCommodityMonth> MarketCommodityMonths { get; set; }
    public DbSet<MarketExposureLimit> MarketExposureLimits { get; set; }
    public DbSet<MarketLimitBreach> MarketLimitBreaches { get; set; }
    public DbSet<AccountingSettings> AccountingSettings { get; set; }
    public DbSet<SpedFiscalSettings> SpedFiscalSettings { get; set; }
    public DbSet<ReinfSettings> ReinfSettings { get; set; }
    public DbSet<ReinfPeriod> ReinfPeriods { get; set; }
    public DbSet<ReinfEvent> ReinfEvents { get; set; }
    public DbSet<ReinfBatch> ReinfBatches { get; set; }
    public DbSet<EcdSettings> EcdSettings { get; set; }
    public DbSet<EcfSettings> EcfSettings { get; set; }
    public DbSet<EcfPartner> EcfPartners { get; set; }
    public DbSet<EcfAdjustment> EcfAdjustments { get; set; }
    public DbSet<AccountingPeriod> AccountingPeriods { get; set; }
    public DbSet<JournalEntry> JournalEntries { get; set; }
    public DbSet<JournalEntryLine> JournalEntryLines { get; set; }
    public DbSet<StandardPosting> StandardPostings { get; set; }
    public DbSet<StandardPostingLine> StandardPostingLines { get; set; }
    public DbSet<OfflinePostingRun> OfflinePostingRuns { get; set; }
    public DbSet<ManagementView> ManagementViews { get; set; }
    public DbSet<ManagementViewLine> ManagementViewLines { get; set; }
    public DbSet<OfflinePostingRunItem> OfflinePostingRunItems { get; set; }
    public DbSet<NfeEmailMessage> NfeEmailMessages { get; set; }
    public DbSet<SalesContract> SalesContracts { get; set; }
    public DbSet<SalesContractPriceFixation> SalesContractsPriceFixations { get; set; }
    public DbSet<SalesContractWashout> SalesContractsWashouts { get; set; }
    public DbSet<SalesContractDeliveryLocation> SalesContractsDeliveryLocations { get; set; }
    public DbSet<SalesContractChangeLog> SalesContractsChangeLogs { get; set; }
    public DbSet<SalesContractComment> SalesContractsComments { get; set; }
    public DbSet<ShippingOrder> ShippingOrders { get; set; }
    public DbSet<SalesInvoice> SalesInvoices { get; set; }
    public DbSet<SalesInvoiceItem> SalesInvoicesItems { get; set; }
    public DbSet<SalesInvoiceNfeXml> SalesInvoiceNfeXmls { get; set; }
    public DbSet<PurchaseInvoiceNfeXml> PurchaseInvoiceNfeXmls { get; set; }
    public DbSet<SalesInvoiceNfeCorrection> SalesInvoiceNfeCorrections { get; set; }
    public DbSet<SalesInvoiceDivergence> SalesInvoiceDivergences { get; set; }
    public DbSet<SapDocumentRequest> SapDocumentRequests { get; set; }
    public DbSet<PurchaseInvoiceNfeCorrection> PurchaseInvoiceNfeCorrections { get; set; }
    public DbSet<PurchaseInvoiceTransportedDocument> PurchaseInvoiceTransportedDocuments { get; set; }
    public DbSet<SalesInvoiceChangeLog> SalesInvoicesChangeLogs { get; set; }
    public DbSet<SalesInvoiceComment> SalesInvoicesComments { get; set; }
    public DbSet<PurchaseInvoice> PurchaseInvoices { get; set; }
    public DbSet<PurchaseInvoiceItem> PurchaseInvoicesItems { get; set; }
    public DbSet<PurchaseInvoiceChangeLog> PurchaseInvoicesChangeLogs { get; set; }
    public DbSet<PurchaseInvoiceComment> PurchaseInvoicesComments { get; set; }
    public DbSet<Agent> Agents { get; set; }
    public DbSet<ShippingTransaction> ShippingTransactions { get; set; }
    public DbSet<StorageEntryTransaction> StorageEntryTransactions { get; set; }
    public DbSet<DocNumber> DocNumbers { get; set; }
    public DbSet<OwnershipTransfer> OwnershipTransfers { get; set; }
    public DbSet<WarehouseReconciliation> WarehouseReconciliations { get; set; }
    public DbSet<WarehouseReconciliationReason> WarehouseReconciliationReasons { get; set; }
    public DbSet<WarehouseReconciliationAttachment> WarehouseReconciliationAttachments { get; set; }
    public DbSet<WarehouseReconciliationRelease> WarehouseReconciliationReleases { get; set; }
    public DbSet<ShipmentLoad> ShipmentLoads { get; set; }
    public DbSet<FiscalCoverageLink> FiscalCoverageLinks { get; set; }
    public DbSet<PurchaseCoveragePlan> PurchaseCoveragePlans { get; set; }
    public DbSet<ShipmentLoadMovement> ShipmentLoadMovements { get; set; }
    public DbSet<ShipmentLoadComment> ShipmentLoadsComments { get; set; }
    public DbSet<ShipmentLoadChangeLog> ShipmentLoadsChangeLogs { get; set; }
    public DbSet<ShipmentLoadDischarge> ShipmentLoadsDischarges { get; set; }
    public DbSet<ShipmentLoadDischargeItem> ShipmentLoadsDischargesItems { get; set; }
    public DbSet<ShipmentLoadTransshipment> ShipmentLoadsTransshipments { get; set; }
    public DbSet<ShipmentLoadPlannedPurchaseContract> ShipmentLoadsPlannedPurchaseContracts { get; set; }
    public DbSet<ShipmentLoadPlannedSalesContract> ShipmentLoadsPlannedSalesContracts { get; set; }
    public DbSet<ShipmentLoadRefusal> ShipmentLoadRefusals { get; set; }
    public DbSet<ShipmentLoadAttachment> ShipmentLoadsAttachments { get; set; }
    public DbSet<PurchaseContractAttachment>  PurchaseContractAttachments { get; set; }
    public DbSet<SalesContractAttachment>  SalesContractAttachments { get; set; }

    public DbSet<ContractTemplate> ContractTemplates { get; set; }
    public DbSet<CompanySignatory> CompanySignatories { get; set; }
    public DbSet<BusinessPartnerSignatory> BusinessPartnerSignatories { get; set; }
    public DbSet<ContractDraft> ContractDrafts { get; set; }
    public DbSet<ContractDraftSigner> ContractDraftSigners { get; set; }

    public DbSet<StorageCharge> StorageCharges { get; set; }
    
    public DbSet<StorageDailyBalance> StorageDailyBalances { get; set; }
    
    public DbSet<StorageInvoice> StorageInvoices { get; set; }
    
    public DbSet<SystemSetup> SystemSetup { get; set; }
    
    public DbSet<Item> Items { get; set; }

    public DbSet<ItemComplement> ItemComplements { get; set; }
    public DbSet<RoyaltyWriteOff> RoyaltyWriteOffs { get; set; }
    public DbSet<RoyaltyWriteOffLine> RoyaltyWriteOffLines { get; set; }
    public DbSet<StorageReturnReconciliation> StorageReturnReconciliations { get; set; }
    public DbSet<PurchaseFiscalReconciliation> PurchaseFiscalReconciliations { get; set; }
    public DbSet<SalesContractFiscalComplement> SalesContractFiscalComplements { get; set; }

    public DbSet<WarehouseComplement> WarehouseComplements { get; set; }
    
    public DbSet<BusinessPartner>  BusinessPartners { get; set; }

    public DbSet<BusinessPartnerNfeEmail> BusinessPartnerNfeEmails { get; set; }
    
    public DbSet<Address> Addresses { get; set; }
    public DbSet<TruckScale> TruckScales { get; set; }
    public DbSet<UserTruckScale> UserTruckScales { get; set; }

    public DbSet<NotificationGroup> NotificationGroups { get; set; }
    public DbSet<NotificationGroupMember> NotificationGroupMembers { get; set; }
    public DbSet<NotificationGroupSubscription> NotificationGroupSubscriptions { get; set; }
    public DbSet<NotificationOutboxMessage> NotificationOutboxMessages { get; set; }
    public DbSet<NotificationDeliveryLog> NotificationDeliveryLogs { get; set; }

    public DbSet<FinancialAccount> FinancialAccounts { get; set; }
    public DbSet<FinancialDocument> FinancialDocuments { get; set; }
    public DbSet<FinancialSettlement> FinancialSettlements { get; set; }
    public DbSet<LegacyNfe> LegacyNfes { get; set; }
    public DbSet<LegacyNfeItem> LegacyNfeItems { get; set; }
    public DbSet<LegacyNfeEvent> LegacyNfeEvents { get; set; }
    public DbSet<FinancialDocumentChangeLog> FinancialDocumentChangeLogs { get; set; }
    public DbSet<FinancialDocumentComposition> FinancialDocumentCompositions { get; set; }
    public DbSet<FinancialAccountEntry> FinancialAccountEntries { get; set; }
    public DbSet<FinancialAccountReconciliation> FinancialAccountReconciliations { get; set; }
    public DbSet<FinancialAccountTransfer> FinancialAccountTransfers { get; set; }

    public DbSet<FiscalInventoryOpeningBalance> FiscalInventoryOpeningBalances { get; set; }
    public DbSet<FiscalStockAdjustment> FiscalStockAdjustments { get; set; }
    public DbSet<FiscalStockPeriod> FiscalStockPeriods { get; set; }
    public DbSet<FiscalStockPeriodEvent> FiscalStockPeriodEvents { get; set; }
    public DbSet<FiscalStockPeriodLayer> FiscalStockPeriodLayers { get; set; }

    public DbSet<ShippingReleaseChange> ShippingReleaseChanges { get; set; }
    public DbSet<PurchaseTransactionChange> PurchaseTransactionChanges { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Configurar todas as relações para NoAction
        foreach (var relationship in modelBuilder.Model.GetEntityTypes()
                     .SelectMany(e => e.GetForeignKeys()))
        {
            relationship.DeleteBehavior = DeleteBehavior.NoAction;
        }

        // Mercado: carimbos em UTC saem com Kind=Utc (OData/REST serializam com o fuso certo). Datas de negócio (DATE) não.
        modelBuilder.Entity<MarketFreightRate>().Property(x => x.CreatedAt).HasConversion(UtcDateTimeConverters.Required);
        modelBuilder.Entity<MarketPriceTable>().Property(x => x.UpdatedAt).HasConversion(UtcDateTimeConverters.Required);
        // ItemName é opcional na ENTRADA (o serviço preenche pelo IItemService), mas a coluna segue NOT NULL.
        modelBuilder.Entity<MarketPriceTable>().Property(x => x.ItemName).IsRequired();
        modelBuilder.Entity<MarketTradeTicket>(t =>
        {
            t.Property(x => x.CreatedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.ApprovedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.BoardApprovedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.RejectedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.CanceledAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.QuotedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.FxQuotedAt).HasConversion(UtcDateTimeConverters.Optional);
        });

        // Mercado (parte 2): linhas da tabela de preços caem com a tabela; instrumentos e destino são Restrict.
        // A boleta (MarketTradeTicket) guarda tabela/linha/destino/instrumento/contrato sem FK, de propósito.
        modelBuilder.Entity<MarketPriceTableLine>()
            .HasOne(x => x.PriceTable).WithMany(x => x.Lines)
            .HasForeignKey(x => x.PriceTableId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MarketPriceTableLine>()
            .HasOne(x => x.Instrument).WithMany()
            .HasForeignKey(x => x.InstrumentCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketPriceTableLine>()
            .HasOne(x => x.FxCurveInstrument).WithMany()
            .HasForeignKey(x => x.FxCurveInstrumentCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketPriceTableLine>()
            .HasOne(x => x.Destination).WithMany()
            .HasForeignKey(x => x.DestinationId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketFreightRate>()
            .HasOne(x => x.Municipality).WithMany()
            .HasForeignKey(x => x.MunicipalityCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketFreightRate>()
            .HasOne(x => x.Destination).WithMany()
            .HasForeignKey(x => x.DestinationId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketPriceTable>()
            .HasOne(x => x.HarvestSeason).WithMany()
            .HasForeignKey(x => x.HarvestSeasonCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketTradeTicket>()
            .HasOne(x => x.HarvestSeason).WithMany()
            .HasForeignKey(x => x.HarvestSeasonCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketTradeTicket>()
            .HasOne(x => x.Municipality).WithMany()
            .HasForeignKey(x => x.MunicipalityCode)
            .OnDelete(DeleteBehavior.Restrict);

        // Mercado (parte 3): carimbos UTC das entidades de hedge.
        modelBuilder.Entity<MarketFuturesTrade>(t =>
        {
            t.Property(x => x.TradedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.CreatedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.UpdatedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.ConfirmedAt).HasConversion(UtcDateTimeConverters.Optional);
        });
        modelBuilder.Entity<MarketFxHedge>(t =>
        {
            t.Property(x => x.TradedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.CreatedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.UpdatedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.ConfirmedAt).HasConversion(UtcDateTimeConverters.Optional);
            t.Property(x => x.SettledAt).HasConversion(UtcDateTimeConverters.Optional);
        });
        modelBuilder.Entity<MarketEfp>(t =>
        {
            t.Property(x => x.CreatedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.CanceledAt).HasConversion(UtcDateTimeConverters.Optional);
        });
        modelBuilder.Entity<MarketBrokerStatement>().Property(x => x.CreatedAt).HasConversion(UtcDateTimeConverters.Required);

        // Mercado (parte 3): contas caem com a corretora/banco; todo o resto é Restrict. O casamento tem duas FKs
        // para a mesma tabela de operações (SQL Server recusa múltiplos caminhos em cascata). Contrato, EFP e
        // fixação nas operações ficam SEM FK, de propósito.
        modelBuilder.Entity<MarketCounterpartyAccount>()
            .HasOne(x => x.Counterparty).WithMany(x => x.Accounts)
            .HasForeignKey(x => x.CounterpartyId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MarketFuturesTrade>()
            .HasOne(x => x.Account).WithMany()
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketFuturesTrade>()
            .HasOne(x => x.Instrument).WithMany()
            .HasForeignKey(x => x.InstrumentCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketFuturesMatch>()
            .HasOne(x => x.OpenTrade).WithMany()
            .HasForeignKey(x => x.OpenTradeId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketFuturesMatch>()
            .HasOne(x => x.CloseTrade).WithMany()
            .HasForeignKey(x => x.CloseTradeId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketFxHedge>()
            .HasOne(x => x.Account).WithMany()
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketEfp>()
            .HasOne(x => x.Account).WithMany()
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketEfp>()
            .HasOne(x => x.Instrument).WithMany()
            .HasForeignKey(x => x.InstrumentCode)
            .OnDelete(DeleteBehavior.Restrict);
        // Mercado (parte 4): itens e vencimentos caem com a commodity; limite de commodity é Restrict (não some
        // com o histórico de estouros); o estouro cai com o limite.
        modelBuilder.Entity<MarketCommodityItem>()
            .HasOne(x => x.Commodity).WithMany(x => x.Items)
            .HasForeignKey(x => x.CommodityCode)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MarketCommodityMonth>()
            .HasOne(x => x.Commodity).WithMany(x => x.Months)
            .HasForeignKey(x => x.CommodityCode)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MarketExposureLimit>()
            .HasOne(x => x.Commodity).WithMany()
            .HasForeignKey(x => x.CommodityCode)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<MarketLimitBreach>()
            .HasOne(x => x.Limit).WithMany()
            .HasForeignKey(x => x.LimitId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MarketExposureLimit>().Property(x => x.UpdatedAt).HasConversion(UtcDateTimeConverters.Optional);
        modelBuilder.Entity<MarketLimitBreach>(t =>
        {
            t.Property(x => x.DetectedAt).HasConversion(UtcDateTimeConverters.Required);
            t.Property(x => x.NotifiedAt).HasConversion(UtcDateTimeConverters.Optional);
        });
        // Uma operação por EFP (guarda no banco contra duas retomadas simultâneas); índice filtrado exige
        // QUOTED_IDENTIFIER ON na sessão que grava (padrão do SqlClient).
        modelBuilder.Entity<MarketFuturesTrade>().HasIndex(x => x.EfpId).IsUnique().HasFilter("[EfpId] IS NOT NULL");
        modelBuilder.Entity<MarketFuturesMatch>().HasIndex(x => new { x.AccountId, x.InstrumentCode });
        modelBuilder.Entity<MarketEfp>().HasIndex(x => x.FixationKey);
        modelBuilder.Entity<MarketEfp>().HasIndex(x => x.ContractKey);
        modelBuilder.Entity<MarketBrokerStatement>()
            .HasOne(x => x.Account).WithMany()
            .HasForeignKey(x => x.AccountId)
            .OnDelete(DeleteBehavior.Restrict);

        // Regra de distribuição: versão única por (regra, vigência); versões e linhas caem em cascata.
        modelBuilder.Entity<DistributionRuleVersion>()
            .HasIndex(x => new { x.RuleCode, x.ValidFrom })
            .IsUnique();
        modelBuilder.Entity<DistributionRuleVersion>()
            .HasOne<DistributionRule>().WithMany(x => x.Versions)
            .HasForeignKey(x => x.RuleCode)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<DistributionRuleLine>()
            .HasOne<DistributionRuleVersion>().WithMany(x => x.Lines)
            .HasForeignKey(x => x.VersionId)
            .OnDelete(DeleteBehavior.Cascade);

        // Contabilidade: um período por ano + mês; documento contábil único por data + lote + sublote + doc;
        // um lançamento vivo por evento de origem (estorno e estornado saem do índice, para poder repetir).
        modelBuilder.Entity<AccountingPeriod>()
            .HasIndex(x => new { x.Year, x.Month })
            .IsUnique();
        modelBuilder.Entity<JournalEntry>()
            .HasIndex(x => new { x.PostingDate, x.Batch, x.SubBatch, x.DocumentNumber })
            .IsUnique();
        modelBuilder.Entity<JournalEntry>()
            .HasIndex(x => new { x.StandardPostingCode, x.SourceDocumentType, x.SourceDocumentKey, x.SourceEvent })
            .IsUnique()
            .HasFilter("[SourceDocumentKey] IS NOT NULL AND [ReversalOfDocEntry] IS NULL AND [ReversedByDocEntry] IS NULL");
        modelBuilder.Entity<JournalEntry>()
            .HasIndex(x => x.ReversalOfDocEntry)
            .IsUnique()
            .HasFilter("[ReversalOfDocEntry] IS NOT NULL");
        modelBuilder.Entity<JournalEntry>()
            .HasOne(x => x.ReversalOf).WithMany()
            .HasForeignKey(x => x.ReversalOfDocEntry)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<JournalEntry>()
            .HasOne(x => x.ReversedBy).WithMany()
            .HasForeignKey(x => x.ReversedByDocEntry)
            .OnDelete(DeleteBehavior.NoAction);
        // Lançamento na conta e transferência excluídos ficam CANCELADOS (CanceledAt), não apagados: somem de toda
        // leitura (saldo, extrato, conciliação, telas). Quem precisa deles usa IgnoreQueryFilters().
        modelBuilder.Entity<FinancialAccountEntry>().HasQueryFilter(x => x.CanceledAt == null);
        modelBuilder.Entity<FinancialAccountTransfer>().HasQueryFilter(x => x.CanceledAt == null);

        // Lançamento padrão: sequência única por código; as sequências caem junto com o cabeçalho.
        modelBuilder.Entity<ManagementViewLine>()
            .HasIndex(x => new { x.ViewCode, x.Code })
            .IsUnique();
        modelBuilder.Entity<ManagementViewLine>()
            .HasOne<ManagementView>().WithMany(x => x.Lines)
            .HasForeignKey(x => x.ViewCode)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<OfflinePostingRunItem>()
            .HasOne<OfflinePostingRun>().WithMany(x => x.Items).HasForeignKey(x => x.RunKey).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<StandardPostingLine>()
            .HasIndex(x => new { x.Code, x.Sequence })
            .IsUnique();
        modelBuilder.Entity<StandardPostingLine>()
            .HasOne<StandardPosting>().WithMany(x => x.Lines)
            .HasForeignKey(x => x.Code)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<JournalEntryLine>()
            .HasOne<JournalEntry>().WithMany(x => x.Lines)
            .HasForeignKey(x => x.DocEntry)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<JournalEntryLine>()
            .HasOne<LedgerAccount>().WithMany()
            .HasForeignKey(x => x.DebitAccountCode)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<JournalEntryLine>()
            .HasOne<LedgerAccount>().WithMany()
            .HasForeignKey(x => x.CreditAccountCode)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<JournalEntryLine>()
            .HasIndex(x => x.DebitAccountCode)
            .IncludeProperties(x => x.Amount);
        modelBuilder.Entity<JournalEntryLine>()
            .HasIndex(x => x.CreditAccountCode)
            .IncludeProperties(x => x.Amount);

        // Um saldo inicial por filial + produto (Kardex Fiscal).
        modelBuilder.Entity<FiscalInventoryOpeningBalance>()
            .HasIndex(x => new { x.BranchCode, x.ItemCode })
            .IsUnique();

        // Ajuste manual do estoque fiscal: numeração AJ000001 única por filial.
        modelBuilder.Entity<FiscalStockAdjustment>()
            .HasIndex(x => new { x.BranchCode, x.DocNumber })
            .IsUnique();

        // Período fiscal: um por filial + ano + mês; eventos e camadas congeladas caem em cascata.
        modelBuilder.Entity<FiscalStockPeriod>()
            .HasIndex(x => new { x.BranchCode, x.Year, x.Month })
            .IsUnique();
        modelBuilder.Entity<FiscalStockPeriodEvent>()
            .HasOne(x => x.Period).WithMany(x => x.Events)
            .HasForeignKey(x => x.PeriodKey)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<FiscalStockPeriodLayer>()
            .HasOne(x => x.Period).WithMany(x => x.Layers)
            .HasForeignKey(x => x.PeriodKey)
            .OnDelete(DeleteBehavior.Cascade);
        
        // Cobre a soma do saldo por lote (StorageAddressesGetService.QueryAll). Sem estas colunas o
        // plano varria STORAGE_TRANSACTIONS inteira e, sem READ_COMMITTED_SNAPSHOT, um romaneio
        // travado de outro lote segurava a lista de lotes até o timeout; cobrindo a soma, vira
        // Index Seek só nos lotes da página.
        modelBuilder.Entity<StorageTransaction>()
            .HasIndex(x => x.StorageAddressCode)
            .IncludeProperties(x => new { x.TransactionType, x.TransactionStatus, x.NetWeight });

        // Não é único: fechar de novo um período já faturado gera outra fatura com os registros
        // que ficaram pendentes (StorageInvoiceClosingService).
        modelBuilder.Entity<StorageInvoice>()
            .HasIndex(x => new { x.StorageAddressCode, x.PeriodStart, x.PeriodEnd })
            .HasFilter($"[Status] <> {(int)StorageInvoiceStatus.Cancelled}");

        // Spec 2026-10-19 parte 3: o documento de saída que fatura a fatura de armazenagem. A fatura não se apaga com
        // documento vinculado (cancelar exige cancelar os documentos antes).
        modelBuilder.Entity<SalesInvoice>()
            .HasOne(x => x.StorageInvoice)
            .WithMany(x => x.SalesInvoices)
            .HasForeignKey(x => x.StorageInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);

        // Invariante "uma transferência de titularidade, uma liberação de embarque",
        // no banco. As outras duas camadas são a guarda de status no confirm e a
        // guarda inversa nos serviços de liberação; esta é a que sobrevive a
        // qualquer caminho novo. Filtrado porque a esmagadora maioria das
        // liberações é comum e tem a coluna nula.
        modelBuilder.Entity<ShipmentRelease>()
            .HasIndex(x => x.OwnershipTransferKey)
            .IsUnique()
            .HasFilter("[OwnershipTransferKey] IS NOT NULL");
        
        // Diferença entre entregue e faturado, mantida pelo próprio SQL Server. Coluna real
        // (ordena, filtra e sai em relatório), mas derivada: assim não depende de nenhum dos
        // serviços que escrevem Quantity/DeliveredQuantity lembrarem de atualizá-la.
        // Entrega ainda não conferida (zerada e em aberto) tem diferença 0, não a quantidade
        // inteira negativa: ali não há divergência apurada, só falta digitar.
        // A precisão precisa ser explícita: sem ela o EF assume decimal(18,2) e a terceira
        // casa das quantidades (ambas DECIMAL(18,3)) seria truncada silenciosamente.
        modelBuilder.Entity<SalesInvoiceItem>()
            .Property(i => i.DeliveryDifference)
            .HasColumnType("DECIMAL(18,3)")
            .HasComputedColumnSql(
                "CASE WHEN [DeliveredQuantity] = 0 " +
                $"AND [DeliveryStatus] = {(int)SalesInvoiceDeliveryStatus.Open} THEN 0 " +
                "ELSE [DeliveredQuantity] - ([Quantity] - [ReturnedQuantityAtDelivery]) END",
                stored: true);

        // Invariante "um dono da diferença de entrega por item de nota", no banco. A regra é
        // mantida por SalesContractsDeliveryDifferenceOwnerService em todo caminho que mexe no
        // ledger; este índice é o que sobrevive a um caminho novo que esqueça de chamá-la —
        // dois donos passariam despercebidos e fariam a quebra ser descontada em dobro.
        // Filtrado porque a esmagadora maioria das linhas NÃO é dona (só uma por item é).
        modelBuilder.Entity<SalesContractAllocation>()
            .HasIndex(x => x.SalesInvoiceItemKey, "IX_SALES_CONTRACTS_ALLOCATIONS_DeliveryDifferenceOwner")
            .IsUnique()
            .HasFilter("[OwnsDeliveryDifference] = 1");

        // Uma chave de NF-e, um documento de entrada registrado. Filtrado porque cancelar precisa
        // LIBERAR a chave para o relançamento — mesma trava já usada no documento de saída.
        modelBuilder.Entity<PurchaseInvoice>()
            .HasIndex(x => x.ChaveNFe)
            .IsUnique()
            .HasFilter($"[ChaveNFe] IS NOT NULL AND [InvoiceStatus] <> {(int)InvoiceStatus.Cancelled}");

        // Busca pela chave da NF-e no documento de saída (GAC-1226 parte B, I-1). Sem ele, a conferência de chave já usada
        // (CustomerTaxDocumentChecks) varria SALES_INVOICES e, sem RCSI, esperava atrás da linha ainda não gravada de outra
        // devolução enquanto o SAP respondia — duas devoluções de chaves diferentes viravam fila. NÃO é único: bancos antigos
        // guardam a mesma chave em mais de um documento (cancelado/devolvido/legado) e o índice único derrubaria a migration
        // no deploy; a unicidade continua nas conferências do serviço. Filtrado só por IS NOT NULL (metade das linhas não
        // tem chave) — o SQL Server usa este filtro com a chave parametrizada; status no filtro não casaria, porque a
        // consulta aceita InvoiceStatus IS NULL. Filtro exige QUOTED_IDENTIFIER ON em SQL cru (a tabela já tinha outros).
        modelBuilder.Entity<SalesInvoice>()
            .HasIndex(x => x.ChaveNFe)
            .HasFilter("[ChaveNFe] IS NOT NULL");

        // Mesmo motivo, mesma transação: a criação do documento confere se o número gerado está livre
        // (SalesInvoicesCreateService, AnyAsync por InvoiceNumber) e, sem índice, também varria a tabela e esperava a outra
        // devolução — só o índice da chave deixava a fila no lugar. NÃO é único: a numeração aceita número digitado e bancos
        // antigos podem ter repetidos; a unicidade continua na própria conferência.
        modelBuilder.Entity<SalesInvoice>()
            .HasIndex(x => x.InvoiceNumber);

        // Mesmo motivo, mesma transação (S-1 da conferência real no SAP de teste): a devolução do cliente relê se o número e
        // a série da nota já estão em outro documento do MESMO cliente (CustomerTaxDocumentChecks.EnsureCustomerNumberNotUsedAsync).
        // Sem índice, varria a tabela e esperava atrás da linha não gravada de outra devolução (medido: 3 s, erro 1222).
        // Número, série e cliente na chave: o número sozinho casa com as NF-e próprias de mesmo número. NÃO é único (a
        // devolução cancelada guarda o número; nota nossa e nota do cliente podem ter o mesmo número) nem filtrado.
        modelBuilder.Entity<SalesInvoice>()
            .HasIndex(x => new { x.TaxDocumentNumber, x.TaxDocumentSeries, x.CardCode });

        // Entrega futura na compra (GAC-1226 parte B): as linhas antigas e o SQL cru nascem como documento comum.
        modelBuilder.Entity<PurchaseInvoice>()
            .Property(x => x.FutureDeliveryRole)
            .HasDefaultValue(PurchaseFutureDeliveryRole.None);

        // Uma nota de entrada do SAP (OPCH), um Documento de Entrada vivo (GAC-1226 fatia 3). Filtrado porque cancelar o
        // documento LIBERA o DocEntry. É a última proteção contra duas notas no Siagro apontando a mesma OPCH: o SAP aceita
        // número repetido do fornecedor e efetiva de novo um esboço já efetivado.
        // Fatia 5: dois universos de DocEntry, como no documento de saída — a devolução de compra marcada para nota
        // (IsNfeReturn = 1) guarda o DocEntry da ORPC, que o SAP numera à parte da OPCH. Só a devolução tem IsNfeReturn = 1.
        modelBuilder.Entity<PurchaseInvoice>()
            .HasIndex(x => x.SapDocEntry, PurchaseInvoiceSapDocEntryIndexName)
            .IsUnique()
            .HasFilter($"[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> {(int)InvoiceStatus.Cancelled} AND [IsNfeReturn] = 0");

        modelBuilder.Entity<PurchaseInvoice>()
            .HasIndex(x => x.SapDocEntry, PurchaseReturnSapDocEntryIndexName)
            .IsUnique()
            .HasFilter($"[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> {(int)InvoiceStatus.Cancelled} AND [IsNfeReturn] = 1");

        // Uma invoice do SAP, um documento de saída ativo (GAC-1226). Filtrado porque cancelar/devolver o documento
        // LIBERA a invoice para um novo vínculo. Dois universos de DocEntry (revisão final B-I1): a devolução marcada
        // para nota (IsNfeReturn = 1) guarda o DocEntry da NOTA DE CRÉDITO (ORIN), que o SAP numera à parte da nota de
        // saída (OINV) — ORIN n e OINV n podem coexistir. Só a devolução tem IsNfeReturn = 1 (SalesInvoicesCreateService
        // grava IsNfeReturn = nfeReturn && Return; o PATCH restaura a coluna): o filtro do índice filtrado do SQL Server
        // não aceita OR/NOT composto, então a divisão é feita por essa coluna só.
        modelBuilder.Entity<SalesInvoice>()
            .HasIndex(x => x.SapDocEntry, SalesInvoiceSapDocEntryIndexName)
            .IsUnique()
            .HasFilter($"[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> {(int)InvoiceStatus.Cancelled} AND [InvoiceStatus] <> {(int)InvoiceStatus.Returned} AND [IsNfeReturn] = 0");

        modelBuilder.Entity<SalesInvoice>()
            .HasIndex(x => x.SapDocEntry, SalesReturnSapDocEntryIndexName)
            .IsUnique()
            .HasFilter($"[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> {(int)InvoiceStatus.Cancelled} AND [InvoiceStatus] <> {(int)InvoiceStatus.Returned} AND [IsNfeReturn] = 1");

        // GAC-1226: divergência entre o efetivo da carga e a NF do SAP. Cascade na NF (documento Pendente excluído leva
        // o registro junto); NoAction na carga. Um registro ABERTO por documento — a anulada libera o índice.
        modelBuilder.Entity<SalesInvoiceDivergence>()
            .HasOne(x => x.SalesInvoice)
            .WithMany()
            .HasForeignKey(x => x.SalesInvoiceKey)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SalesInvoiceDivergence>()
            .HasOne<ShipmentLoad>()
            .WithMany(x => x.InvoiceDivergences)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<SalesInvoiceDivergence>()
            .HasIndex(x => x.ShipmentLoadKey);
        modelBuilder.Entity<SalesInvoiceDivergence>()
            .HasIndex(x => x.SalesInvoiceKey)
            .IsUnique()
            .HasFilter($"[Status] = {(int)SalesInvoiceDivergenceStatus.Open}");

        // GAC-1226 cobertura fiscal: padrões das linhas antigas (true e 24). ValueGeneratedNever porque, com padrão
        // diferente do default do CLR, o EF trataria false/0 como "não informado" e gravaria o padrão do banco.
        modelBuilder.Entity<SapIntegrationSettings>(b =>
        {
            b.Property(x => x.CoverageRequireSameItem).HasDefaultValue(true).ValueGeneratedNever();
            b.Property(x => x.NfeCancellationDeadlineHours).HasDefaultValue(Domain.Entities.SapIntegrationSettings.DefaultNfeCancellationDeadlineHours).ValueGeneratedNever();
        });

        // GAC-1226 cobertura fiscal: vínculo NF × entrega × contrato. Nunca apagado (Restrict em tudo). Um vínculo
        // ativo/pendente do sistema por combinação; os manuais e os estornados ficam fora do índice.
        modelBuilder.Entity<FiscalCoverageLink>(b =>
        {
            b.HasOne(x => x.SalesInvoiceItem).WithMany().HasForeignKey(x => x.SalesInvoiceItemKey).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.DeliveryItem).WithMany().HasForeignKey(x => x.DeliveryItemKey).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.SalesContract).WithMany().HasForeignKey(x => x.SalesContractKey).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.ShipmentLoad).WithMany().HasForeignKey(x => x.ShipmentLoadKey).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.SalesInvoiceItemKey, x.DeliveryItemKey, x.SalesContractKey, x.ShipmentLoadKey })
                .IsUnique()
                .HasFilter($"[Status] <> {(int)FiscalCoverageStatus.Reversed} AND [Origin] = {(int)FiscalCoverageOrigin.System} AND [Side] = {(int)FiscalCoverageSide.Sale}");
            b.Property(x => x.Side).HasDefaultValue(FiscalCoverageSide.Sale);
            // Leitura por linha de NF (sincronização, saldo da linha): o índice único acima é filtrado e não a atende.
            b.HasIndex(x => x.SalesInvoiceItemKey);
            b.HasIndex(x => x.DeliveryItemKey);
            b.HasIndex(x => x.SalesContractKey);
            b.HasIndex(x => x.ShipmentLoadKey);

            // Cobertura da compra: mesma tabela, outras três chaves. Um vínculo ativo/pendente do sistema por combinação.
            b.HasOne(x => x.PurchaseInvoiceItem).WithMany().HasForeignKey(x => x.PurchaseInvoiceItemKey).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.PurchaseContract).WithMany().HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.StorageTransaction).WithMany().HasForeignKey(x => x.StorageTransactionKey).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.PurchaseInvoiceItemKey, x.StorageTransactionKey, x.PurchaseContractKey })
                .IsUnique()
                .HasFilter($"[Side] = {(int)FiscalCoverageSide.Purchase} AND [Status] <> {(int)FiscalCoverageStatus.Reversed} AND [Origin] = {(int)FiscalCoverageOrigin.System}");
            b.HasIndex(x => x.PurchaseInvoiceItemKey);
            b.HasIndex(x => x.PurchaseContractKey);
            b.HasIndex(x => x.StorageTransactionKey);

            // Cada lado preenche só as suas chaves.
            b.ToTable(t => t.HasCheckConstraint("CK_FISCAL_COVERAGE_LINKS_Side",
                "([Side] = 0 AND [SalesContractKey] IS NOT NULL AND [DeliveryItemKey] IS NOT NULL AND [PurchaseInvoiceItemKey] IS NULL AND [PurchaseContractKey] IS NULL AND [StorageTransactionKey] IS NULL) " +
                "OR ([Side] = 1 AND [PurchaseInvoiceItemKey] IS NOT NULL AND [PurchaseContractKey] IS NOT NULL AND [SalesInvoiceItemKey] IS NULL AND [SalesContractKey] IS NULL AND [DeliveryItemKey] IS NULL AND [ShipmentLoadKey] IS NULL)"));
        });

        // GAC-1226 compra: plano de cobertura por linha de NF de compra. Some com a linha (Cascade); contrato e romaneio Restrict.
        modelBuilder.Entity<PurchaseCoveragePlan>(b =>
        {
            b.HasOne(x => x.PurchaseInvoiceItem).WithMany().HasForeignKey(x => x.PurchaseInvoiceItemKey).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.PurchaseContract).WithMany().HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(x => x.StorageTransaction).WithMany().HasForeignKey(x => x.StorageTransactionKey).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.PurchaseInvoiceItemKey, x.PurchaseContractKey, x.StorageTransactionKey }).IsUnique().HasFilter(null);
        });

        // GAC-1226 parte B: registro de cada escrita no SAP. Sem FK (o documento pode sumir; o log fica). Índices de consulta.
        modelBuilder.Entity<SapDocumentRequest>()
            .HasIndex(x => new { x.DocumentType, x.DocumentKey });
        modelBuilder.Entity<SapDocumentRequest>()
            .HasIndex(x => x.Reference);

        modelBuilder.Entity<PurchaseInvoiceNfeXml>()
            .HasIndex(x => new { x.PurchaseInvoiceKey, x.Kind });

        // CC-e: uma sequência por documento. Restrict: documento com NF-e autorizada nunca é apagado
        // (NfeLock.EnsureDeletable), então o apagar do rascunho nunca encontra cartas.
        modelBuilder.Entity<SalesInvoiceNfeCorrection>()
            .HasIndex(x => new { x.SalesInvoiceKey, x.Sequence })
            .IsUnique();
        modelBuilder.Entity<SalesInvoiceNfeCorrection>()
            .HasOne(x => x.SalesInvoice)
            .WithMany(x => x.NfeCorrections)
            .HasForeignKey(x => x.SalesInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);

        // CT-e de frete: documentos transportados somem com o CT-e (Cascade); os vínculos com a NF de venda e com a
        // entrada transportada são Restrict, como as demais auto-relações, e opcionais (a chave pode não existir no sistema).
        modelBuilder.Entity<PurchaseInvoiceTransportedDocument>()
            .HasIndex(x => new { x.PurchaseInvoiceKey, x.AccessKey })
            .IsUnique();
        modelBuilder.Entity<PurchaseInvoiceTransportedDocument>()
            .HasOne(x => x.PurchaseInvoice)
            .WithMany(x => x.TransportedDocuments)
            .HasForeignKey(x => x.PurchaseInvoiceKey)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PurchaseInvoiceTransportedDocument>()
            .HasOne(x => x.SalesInvoice)
            .WithMany()
            .HasForeignKey(x => x.SalesInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PurchaseInvoiceTransportedDocument>()
            .HasOne(x => x.TransportedPurchaseInvoice)
            .WithMany()
            .HasForeignKey(x => x.TransportedPurchaseInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseInvoiceNfeCorrection>()
            .HasIndex(x => new { x.PurchaseInvoiceKey, x.Sequence })
            .IsUnique();
        modelBuilder.Entity<PurchaseInvoiceNfeCorrection>()
            .HasOne(x => x.PurchaseInvoice)
            .WithMany(x => x.NfeCorrections)
            .HasForeignKey(x => x.PurchaseInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);

        // Auto-relação: a NF de remessa aponta a NF de venda futura que a antecipou. Restrict, e
        // não Cascade — apagar a nota futura não pode levar as remessas junto.
        modelBuilder.Entity<PurchaseInvoice>()
            .HasOne(x => x.PurchaseInvoiceOrigin)
            .WithMany()
            .HasForeignKey(x => x.PurchaseInvoiceOriginKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseInvoiceItem>()
            .HasOne(x => x.PurchaseInvoiceItemOrigin)
            .WithMany()
            .HasForeignKey(x => x.PurchaseInvoiceItemOriginKey)
            .OnDelete(DeleteBehavior.Restrict);

        // Contra-nota → escrituração do produtor (spec 2026-10-10 D12). Restrict como as auto-relações acima: a
        // escrituração confirmada não é excluída, e a contra-nota (dependente) some sem levar nada junto.
        modelBuilder.Entity<PurchaseInvoice>()
            .HasOne(x => x.ProducerInvoice)
            .WithMany()
            .HasForeignKey(x => x.ProducerInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseInvoiceItem>()
            .HasOne(x => x.ProducerInvoiceItem)
            .WithMany()
            .HasForeignKey(x => x.ProducerInvoiceItemKey)
            .OnDelete(DeleteBehavior.Restrict);

        // Complemento de valor próprio → item da nota original (spec 2026-10-14). Restrict como as auto-relações acima:
        // o spec escreveu NoAction, que no SQL Server é o MESMO DDL (ON DELETE NO ACTION); Restrict casa com as vizinhas
        // e com o snapshot. A original autorizada não é excluída, e o complemento (dependente) some sem levar nada junto.
        modelBuilder.Entity<PurchaseInvoiceItem>()
            .HasOne(x => x.ComplementedItem)
            .WithMany()
            .HasForeignKey(x => x.ComplementedItemKey)
            .OnDelete(DeleteBehavior.Restrict);

        // Complemento de ICMS da saída (spec 2026-10-18): mesma auto-relação Restrict (= NO ACTION no SQL Server).
        modelBuilder.Entity<SalesInvoiceItem>()
            .HasOne(x => x.ComplementedItem)
            .WithMany()
            .HasForeignKey(x => x.ComplementedItemKey)
            .OnDelete(DeleteBehavior.Restrict);

        // FK OPCIONAL de propósito: entrada NORMAL não tem origem de saída, e uma FK obrigatória
        // viraria INNER JOIN zerando a coleção inteira.
        modelBuilder.Entity<PurchaseInvoiceItem>()
            .HasOne(x => x.SalesInvoiceItem)
            .WithMany()
            .HasForeignKey(x => x.SalesInvoiceItemKey)
            .OnDelete(DeleteBehavior.Restrict);

        // FK OPCIONAL, como a de origem acima: entrada de insumo/serviço não tem contrato, e uma FK
        // obrigatória viraria INNER JOIN zerando a coleção inteira de itens.
        // Restrict porque apagar um contrato não pode apagar a linha fiscal que o referencia.
        modelBuilder.Entity<PurchaseInvoiceItem>()
            .HasOne(x => x.PurchaseContract)
            .WithMany()
            .HasForeignKey(x => x.PurchaseContractKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Address>()
            .HasKey(a => new { a.CardCode, a.AddressName, a.AdresType });

        // Conjunto: reboques caem com o conjunto; veículo usado em conjunto não pode ser excluído.
        modelBuilder.Entity<TruckCombinationTrailer>(e =>
        {
            e.HasIndex(x => new { x.CombinationCode, x.TrailerTruckCode }).IsUnique();
            e.HasOne<TruckCombination>().WithMany(x => x.Trailers)
                .HasForeignKey(x => x.CombinationCode)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BranchNfeSeries>(e =>
        {
            e.HasKey(x => new { x.BranchCode, x.Series });
            e.HasOne(x => x.Settings)
                .WithMany(x => x.SeriesList)
                .HasForeignKey(x => x.BranchCode)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BranchCteSeries>(e =>
        {
            e.HasKey(x => new { x.BranchCode, x.Series });
            e.HasOne(x => x.Settings)
                .WithMany(x => x.SeriesList)
                .HasForeignKey(x => x.BranchCode)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BranchMdfeSeries>(e =>
        {
            e.HasKey(x => new { x.BranchCode, x.Series });
            e.HasOne(x => x.Settings)
                .WithMany(x => x.SeriesList)
                .HasForeignKey(x => x.BranchCode)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TransportDocument>(e =>
        {
            e.HasIndex(x => x.FreightOrderKey);
            // Número só existe depois do Confirmar; a unicidade vale só para quem já tem número.
            e.HasIndex(x => new { x.BranchCode, x.Series, x.Number })
                .IsUnique()
                .HasFilter("[Number] IS NOT NULL");
            e.HasIndex(x => x.AccessKey);
            e.HasMany(x => x.Parties).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.NfeKeys).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Quantities).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Components).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Xmls).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Corrections).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Endorsements).WithOne(x => x.TransportDocument).HasForeignKey(x => x.TransportDocumentKey).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReinfSettings>(e => e.HasIndex(x => x.TaxIdRoot).IsUnique());
        modelBuilder.Entity<ReinfPeriod>(e => e.HasIndex(x => new { x.TaxIdRoot, x.Period }).IsUnique());
        modelBuilder.Entity<ReinfEvent>(e =>
        {
            e.HasIndex(x => new { x.TaxIdRoot, x.Period, x.Type });
            e.HasIndex(x => x.BatchKey);
        });
        modelBuilder.Entity<ReinfBatch>(e => e.HasIndex(x => x.Protocol));

        modelBuilder.Entity<FreightOrder>(e =>
        {
            e.HasIndex(x => new { x.BranchCode, x.Code }).IsUnique();
            e.HasMany<TransportDocument>().WithOne().HasForeignKey(x => x.FreightOrderKey)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FreightInvoice>(e =>
        {
            e.HasIndex(x => new { x.BranchCode, x.Code }).IsUnique();
            e.HasMany(x => x.Items).WithOne(x => x.Invoice).HasForeignKey(x => x.InvoiceKey).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FreightInvoiceItem>(e =>
        {
            e.HasOne(x => x.TransportDocument).WithMany().HasForeignKey(x => x.TransportDocumentKey)
                .OnDelete(DeleteBehavior.Restrict);
            // Um CT-e em no máximo uma fatura ativa. Filtro por igualdade simples (índice filtrado não aceita NOT IN).
            e.HasIndex(x => x.TransportDocumentKey).IsUnique().HasFilter("[IsActive] = 1");
        });

        modelBuilder.Entity<TransportManifest>(e =>
        {
            // Número só existe depois do Confirmar; a unicidade vale só para quem já tem número.
            e.HasIndex(x => new { x.BranchCode, x.Series, x.Number })
                .IsUnique()
                .HasFilter("[Number] IS NOT NULL");
            e.HasIndex(x => x.AccessKey);
            e.HasMany(x => x.Ctes).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.LoadingCities).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.RouteUfs).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Vehicles).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Drivers).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Contractors).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Payments).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Seals).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Xmls).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Events).WithOne(x => x.Manifest).HasForeignKey(x => x.ManifestKey).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TransportManifestPayment>(e =>
        {
            e.HasMany(x => x.Components).WithOne(x => x.Payment).HasForeignKey(x => x.PaymentKey).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Installments).WithOne(x => x.Payment).HasForeignKey(x => x.PaymentKey).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TransportManifestCte>(e =>
        {
            // CT-e vinculado a MDF-e não se exclui (o delete do CT-e só vale para rascunho sem número, que
            // não entra em MDF-e).
            e.HasOne(x => x.TransportDocument).WithMany().HasForeignKey(x => x.TransportDocumentKey)
                .OnDelete(DeleteBehavior.Restrict);
            // Um CT-e em no máximo um MDF-e ativo. IsActive é mantido pelos serviços; o filtro é igualdade
            // simples porque índice filtrado não aceita NOT IN (e exige QUOTED_IDENTIFIER ON no sqlcmd: -I).
            e.HasIndex(x => x.TransportDocumentKey).IsUnique().HasFilter("[IsActive] = 1");
        });

        modelBuilder.Entity<CteNumberToVoid>(e =>
            e.HasIndex(x => new { x.BranchCode, x.Series, x.Number }).IsUnique());

        modelBuilder.Entity<ReceivedDfe>(e =>
        {
            e.HasIndex(x => new { x.BranchCode, x.AccessKey }).IsUnique();
            e.HasIndex(x => x.IssueDate);
            // Caixa do SAPB1: mesma ordem da tela (emissão decrescente e, no empate, o Id da PK); o INCLUDE serve à contagem.
            e.HasIndex(x => new { x.Source, x.ManifestationStatus, x.BranchCode, x.IssueDate })
                .IsDescending(false, false, false, true)
                .IncludeProperties(x => x.Situation);
            // Cópia do add-on fiscal (SAPB1): não é único, o upsert é por filial + chave. O INCLUDE leva o filtro do rodízio
            // da releitura; sem ele o SQL Server prefere varrer a tabela.
            e.HasIndex(x => x.AddonDocumentId).IncludeProperties(x => new
                { x.Source, x.SapDocEntry, x.SapIsDraft, x.PurchaseInvoiceDocEntry, x.Situation });
            // Linhas com documento de entrada, relidas a cada rodada da cópia para a situação da cobertura e o papel na entrega
            // futura.
            e.HasIndex(x => x.PurchaseInvoiceDocEntry).IncludeProperties(x => new
                { x.Source, x.CoverageSituation, x.FutureDeliveryRole });
            e.Property(x => x.Source).HasDefaultValue(ReceivedDfeSource.Sefaz);
            e.Property(x => x.CoverageSituation).HasDefaultValue(ReceivedDfeCoverageSituation.None);
            e.Property(x => x.FutureDeliveryRole).HasDefaultValue(PurchaseFutureDeliveryRole.None);
            e.Property(x => x.SapIsDraft).HasDefaultValue(false);
        });

        modelBuilder.Entity<ItemComplement>()
            .HasKey(x => x.ItemCode);

        // 1:1 com o contrato; excluir o contrato exclui o complemento (tabela filha não pode quebrar o delete do pai).
        modelBuilder.Entity<SalesContractFiscalComplement>(e =>
        {
            e.HasKey(x => x.SalesContractKey);
            e.HasOne(x => x.SalesContract).WithOne()
                .HasForeignKey<SalesContractFiscalComplement>(x => x.SalesContractKey)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WarehouseComplement>()
            .HasKey(x => x.WarehouseCode);

        // Fila do e-mail da NF-e: a varredura lê por (Status, CreatedAt); o gatilho automático é único por
        // documento e evento (o reenvio manual pode repetir).
        modelBuilder.Entity<NfeEmailMessage>(e =>
        {
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            e.HasIndex(x => new { x.DocumentType, x.DocumentKey, x.EventType })
                .IsUnique()
                .HasFilter($"[Trigger] = {(int)NfeEmailTrigger.Automatic}");
        });

        modelBuilder.Entity<BusinessPartnerNfeEmail>(e =>
        {
            e.HasIndex(x => new { x.CardCode, x.Email }).IsUnique();
            e.HasOne(x => x.BusinessPartner).WithMany(bp => bp.NfeEmails)
                .HasForeignKey(x => x.CardCode)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Address>()
            .HasOne(a => a.BusinessPartner)
            .WithMany(bp => bp.Addresses)
            .HasForeignKey(a => a.CardCode);

        // STORAGE_TRANSACTIONS aponta a carga por DUAS chaves de significados opostos:
        // ShipmentLoadKey é o romaneio MONTADO na carga (o que entrou) e
        // RefusedFromShipmentLoadKey é a devolução gerada pela RECUSA dela (o que voltou).
        // Com duas FKs para a mesma entidade e duas coleções inversas a convenção do EF não
        // tem como parear sozinha, e emparelharia errado em silêncio — o que faria
        // ShipmentLoadsRecalculateTotalService somar a devolução no volume embarcado.
        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany(x => x.Transactions)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.RefusedFromShipmentLoad)
            .WithMany(x => x.RefusalReturns)
            .HasForeignKey(x => x.RefusedFromShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        // GAC-1216: a carga do romaneio é uma VIEW (criada por migration com SQL à mão), e não
        // tabela — ToView tira a entidade das migrations geradas. A navegação 1:1 é o que deixa o
        // OData filtrar/ordenar as listas por LoadLink/LoadCode com um LEFT JOIN.
        modelBuilder.Entity<StorageTransactionLoadLink>()
            .ToView("STORAGE_TRANSACTIONS_LOAD_LINKS");

        // Lista unificada de saídas (Siagro + legado): VIEW criada por migration com SQL à mão.
        // As navegações são opcionais (LEFT JOIN): cada linha tem SalesInvoice OU LegacyNfe.
        modelBuilder.Entity<SalesInvoiceListRow>(e =>
        {
            e.ToView("SALES_INVOICE_LIST_ROWS");
            e.HasKey(x => x.Key);
            e.Property(x => x.LegacyTotalAmount).HasPrecision(18, 2);
            e.HasOne(x => x.Branch).WithMany().HasForeignKey(x => x.BranchCode).IsRequired(false);
            e.HasOne(x => x.SalesInvoice).WithOne().HasForeignKey<SalesInvoiceListRow>(x => x.Key).IsRequired(false);
            e.HasOne(x => x.LegacyNfe).WithOne().HasForeignKey<SalesInvoiceListRow>(x => x.Key).IsRequired(false);
        });

        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.LoadLink)
            .WithOne()
            .HasForeignKey<StorageTransactionLoadLink>(x => x.StorageTransactionKey);

        // Mesma armadilha do par acima, agora com SALES_INVOICES: SalesInvoiceKey é o romaneio
        // FATURADO na nota (o que ela consumiu) e GeneratedByReturnInvoiceKey é a devolução ao
        // armazém gerada pelo retorno dela (o que voltou). Duas navegações para a mesma entidade
        // deixam a convenção ambígua, e ela pode pendurar a segunda em SalesTransactions — o que
        // faria a devolução contar como embarque da nota. As duas são declaradas à mão por isso.
        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.SalesInvoice)
            .WithMany(x => x.SalesTransactions)
            .HasForeignKey(x => x.SalesInvoiceKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Sem coleção inversa de propósito: a nota não precisa navegar para a devolução (quem
        // faz isso é a consulta por GeneratedByReturnInvoiceKey), e uma coleção a mais no
        // SalesInvoice entraria no EDM do OData sem ninguém pedir.
        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.GeneratedByReturnInvoice)
            .WithMany()
            .HasForeignKey(x => x.GeneratedByReturnInvoiceKey)
            .OnDelete(DeleteBehavior.NoAction);

        // As quatro FKs do ticket de descarga são NoAction. A carga apaga as filhas à mão
        // (ShipmentLoadsDeleteService); e cascade a partir da NOTA faria cancelar/excluir nota
        // levar embora, em silêncio, a evidência física que libera o pagamento do frete.
        modelBuilder.Entity<ShipmentLoadDischarge>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany(x => x.Discharges)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        // GAC-1171 (rateio): o rateio pertence ao ticket e vai junto com ele (Cascade). As FKs para
        // a nota e para a linha seguem NoAction, como eram no ticket: é o que sustenta a trava de
        // exclusão da nota com descarga registrada (o ticket é a evidência do frete).
        modelBuilder.Entity<ShipmentLoadDischargeItem>()
            .HasOne(x => x.Discharge)
            .WithMany(x => x.Items)
            .HasForeignKey(x => x.DischargeKey)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ShipmentLoadDischargeItem>()
            .HasOne(x => x.SalesInvoice)
            .WithMany()
            .HasForeignKey(x => x.SalesInvoiceKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadDischargeItem>()
            .HasOne(x => x.SalesInvoiceItem)
            .WithMany()
            .HasForeignKey(x => x.SalesInvoiceItemKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadDischarge>()
            .HasOne(x => x.Attachment)
            .WithMany()
            .HasForeignKey(x => x.AttachmentKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadAttachment>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany(x => x.Attachments)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        // GAC-1185: contratos planejados da carga: FKs NoAction; a carga apaga as linhas à mão.
        modelBuilder.Entity<ShipmentLoadPlannedPurchaseContract>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany(x => x.PlannedPurchaseContracts)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadPlannedPurchaseContract>()
            .HasOne(x => x.Contract)
            .WithMany(x => x.PlannedShipmentLoads)
            .HasForeignKey(x => x.ContractKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadPlannedSalesContract>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany(x => x.PlannedSalesContracts)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadPlannedSalesContract>()
            .HasOne(x => x.Contract)
            .WithMany(x => x.PlannedShipmentLoads)
            .HasForeignKey(x => x.ContractKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Rodada 2: o planejado aponta para a liberação. NoAction como as demais — quem exclui a
        // liberação (ShipmentReleasesDeleteService / SalesShipmentReleasesDeleteService) remove as
        // linhas planejadas à mão.
        modelBuilder.Entity<ShipmentLoadPlannedPurchaseContract>()
            .HasOne(x => x.ShipmentRelease)
            .WithMany()
            .HasForeignKey(x => x.ShipmentReleaseKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadPlannedSalesContract>()
            .HasOne(x => x.SalesShipmentRelease)
            .WithMany()
            .HasForeignKey(x => x.SalesShipmentReleaseKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Com coluna anulável o EF filtra o índice único sozinho ("IS NOT NULL"). Aqui o filtro
        // sai de propósito: índice filtrado exige QUOTED_IDENTIFIER ON em toda conexão que grava
        // na tabela, e sem ele o NULL conta como valor — a linha anterior à rodada 2 (sem
        // liberação) continua única por (carga, contrato), que é a regra que ela sempre teve.
        modelBuilder.Entity<ShipmentLoadPlannedPurchaseContract>()
            .HasIndex(x => new { x.ShipmentLoadKey, x.ContractKey, x.ShipmentReleaseKey })
            .IsUnique()
            .HasFilter(null);

        modelBuilder.Entity<ShipmentLoadPlannedSalesContract>()
            .HasIndex(x => new { x.ShipmentLoadKey, x.ContractKey, x.SalesShipmentReleaseKey })
            .IsUnique()
            .HasFilter(null);

        // GAC-1181: as duas FKs do transbordo são NoAction — ShipmentLoadsDeleteService remove os
        // filhos à mão, e o romaneio de entrada não pode arrastar o transbordo num delete.
        modelBuilder.Entity<ShipmentLoadTransshipment>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany(x => x.Transshipments)
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadTransshipment>()
            .HasOne(x => x.EntryStorageTransaction)
            .WithMany()
            .HasForeignKey(x => x.EntryStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        // GAC-1181: um romaneio de entrada pertence a no máximo UM transbordo. A unicidade vinha
        // por convenção do EF (par de navegações singulares) e é declarada aqui para não sumir em
        // silêncio se as navegações mudarem.
        modelBuilder.Entity<ShipmentLoadTransshipment>()
            .HasIndex(x => x.EntryStorageTransactionKey)
            .IsUnique()
            .HasFilter("[EntryStorageTransactionKey] IS NOT NULL");

        // GAC-1181 fase 2 (Task 4): mesmo molde da entrada, para a saída do LOTE em armazém
        // próprio — NoAction pelo mesmo motivo (ShipmentLoadsDeleteService remove os filhos à
        // mão), e único porque um romaneio de saída fecha no máximo UM transbordo.
        modelBuilder.Entity<ShipmentLoadTransshipment>()
            .HasOne(x => x.LotExitStorageTransaction)
            .WithMany()
            .HasForeignKey(x => x.LotExitStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadTransshipment>()
            .HasIndex(x => x.LotExitStorageTransactionKey)
            .IsUnique()
            .HasFilter("[LotExitStorageTransactionKey] IS NOT NULL");

        // Recusa em dois tempos (spec 2026-10-09). NoAction nas duas FKs: a recusa é histórico da carga e das
        // devoluções. Índice único FILTRADO: no máximo uma recusa Pendente por carga — a trava de situação da carga
        // é a primeira linha, este índice a segunda. ⚠️ índice filtrado exige QUOTED_IDENTIFIER ON no sqlcmd (-I).
        modelBuilder.Entity<ShipmentLoadRefusal>()
            .HasOne(x => x.ShipmentLoad)
            .WithMany()
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShipmentLoadRefusal>()
            .HasIndex(x => x.ShipmentLoadKey)
            .IsUnique()
            .HasFilter($"[Status] = {(int)ShipmentLoadRefusalStatus.Pending}");

        modelBuilder.Entity<SalesInvoice>()
            .HasOne<ShipmentLoadRefusal>()
            .WithMany()
            .HasForeignKey(x => x.ShipmentLoadRefusalKey)
            .OnDelete(DeleteBehavior.NoAction);

        // GAC-1213: romaneio (12 ou 18) gerado pela recusa desta devolução. NoAction: histórico.
        modelBuilder.Entity<SalesInvoice>()
            .HasOne<StorageTransaction>()
            .WithMany()
            .HasForeignKey(x => x.RefusalStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.ShipmentLoadTransshipment)
            .WithMany()
            .HasForeignKey(x => x.ShipmentLoadTransshipmentKey)
            .OnDelete(DeleteBehavior.NoAction);

        // STORAGE_TRANSACTIONS e SHIPMENT_RELEASES se apontam em DUAS direções de significados
        // opostos: StorageTransaction.ShipmentReleaseKey é "este romaneio CONSOME a liberação", e
        // ShipmentRelease.GeneratedByStorageTransactionKey é "esta liberação NASCEU deste romaneio"
        // (a devolução ao armazém). Mesma armadilha dos dois pares acima: sem as duas declaradas à
        // mão, a convenção pode pendurar a segunda em ShipmentRelease.Transactions — e o romaneio
        // de devolução passaria a contar como romaneio da liberação, fazendo o saldo dela nascer
        // NEGATIVO (o tipo 12 entra subtraindo no eixo de venda de CalculateShippedAsync).
        modelBuilder.Entity<StorageTransaction>()
            .HasOne(x => x.ShipmentRelease)
            .WithMany(x => x.Transactions)
            .HasForeignKey(x => x.ShipmentReleaseKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Sem coleção inversa de propósito, como no par de SALES_INVOICES acima: o romaneio não
        // precisa navegar para a liberação que gerou, e uma coleção a mais entraria no EDM do
        // OData sem ninguém pedir. Não é única — uma devolução com romaneios de contratos
        // diferentes emite uma liberação por contrato.
        modelBuilder.Entity<ShipmentRelease>()
            .HasOne(x => x.GeneratedByStorageTransaction)
            .WithMany()
            .HasForeignKey(x => x.GeneratedByStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Duas navegações para contratos DIFERENTES, declaradas à mão porque a convenção
        // emparelha errado em silêncio. WithMany() SEM coleção inversa: uma coleção nova no
        // contrato entraria no EDM do OData sem ninguém pedir.
        modelBuilder.Entity<FinancialDocument>()
            .HasOne(x => x.PurchaseContract).WithMany()
            .HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<FinancialDocument>()
            .HasOne(x => x.SalesContract).WithMany()
            .HasForeignKey(x => x.SalesContractKey).OnDelete(DeleteBehavior.NoAction);

        // Composição (spec 2026-10-13, títulos firmes): duas FKs para a MESMA tabela, declaradas à mão para a convenção
        // não emparelhar errado; WithMany() SEM coleção inversa (entraria no EDM). NoAction: título financeiro não some.
        // Os índices das duas colunas vêm da convenção de FK.
        modelBuilder.Entity<FinancialDocumentComposition>()
            .HasOne<FinancialDocument>().WithMany()
            .HasForeignKey(x => x.ProvisionalDocumentKey).OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<FinancialDocumentComposition>()
            .HasOne<FinancialDocument>().WithMany()
            .HasForeignKey(x => x.ComposedDocumentKey).OnDelete(DeleteBehavior.NoAction);

        // Washout: Restrict para o contrato e para a fixação — nenhum dos dois pode sumir debaixo
        // de um washout (o estorno de fixação e a retirada da aprovação já recusam antes). NoAction
        // para o título, no mesmo padrão das FKs de FinancialDocument.
        // Liberação de pagamento (GAC-1188): uma linha por contrato e departamento; some com o contrato.
        modelBuilder.Entity<PurchaseContractPaymentRelease>()
            .HasOne(x => x.PurchaseContract).WithMany(x => x.PaymentReleases)
            .HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<PurchaseContractPaymentRelease>()
            .HasIndex(x => new { x.PurchaseContractKey, x.Department }).IsUnique();

        modelBuilder.Entity<PurchaseContractPaymentReleaseHistory>()
            .HasOne(x => x.PurchaseContract).WithMany(x => x.PaymentReleaseHistory)
            .HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<PurchaseContractPaymentReleaseHistory>()
            .HasIndex(x => new { x.PurchaseContractKey, x.Department, x.ChangedAt });

        modelBuilder.Entity<PurchaseContractWashout>()
            .HasOne(x => x.PurchaseContract).WithMany(x => x.Washouts)
            .HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseContractWashout>()
            .HasOne(x => x.PriceFixation).WithMany()
            .HasForeignKey(x => x.PriceFixationKey).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseContractWashout>()
            .HasOne(x => x.FinancialDocument).WithMany()
            .HasForeignKey(x => x.FinancialDocumentKey).OnDelete(DeleteBehavior.NoAction);

        // Washout de venda: mesmo desenho do de compra — Restrict para o contrato e para a fixação, NoAction para o título.
        modelBuilder.Entity<SalesContractWashout>()
            .HasOne(x => x.SalesContract).WithMany(x => x.Washouts)
            .HasForeignKey(x => x.SalesContractKey).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<SalesContractWashout>()
            .HasOne(x => x.PriceFixation).WithMany()
            .HasForeignKey(x => x.PriceFixationKey).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<SalesContractWashout>()
            .HasOne(x => x.FinancialDocument).WithMany()
            .HasForeignKey(x => x.FinancialDocumentKey).OnDelete(DeleteBehavior.NoAction);

        // Minutas (spec 2026-09-21). Duas FKs anuláveis para o contrato de compra e de venda,
        // exatamente uma preenchida: uma tabela só evita duplicar cada serviço como a Tagui fez.
        // NoAction nas duas — o contrato não some debaixo da minuta (anexo assinado aponta pra ele).
        modelBuilder.Entity<ContractDraft>()
            .HasOne(x => x.PurchaseContract).WithMany(x => x.Drafts)
            .HasForeignKey(x => x.PurchaseContractKey).OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ContractDraft>()
            .HasOne(x => x.SalesContract).WithMany(x => x.Drafts)
            .HasForeignKey(x => x.SalesContractKey).OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ContractDraft>()
            .HasOne(x => x.Template).WithMany()
            .HasForeignKey(x => x.TemplateKey).OnDelete(DeleteBehavior.NoAction);

        // XOR escrito com AND/OR, não com <> entre dois "IS NULL": T-SQL não trata predicado como
        // valor comparável — "([X] IS NULL) <> ([Y] IS NULL)" é erro de sintaxe no SQL Server
        // ("Incorrect syntax near '<'"), descoberto aplicando esta migration em Yokotobi-Development.
        modelBuilder.Entity<ContractDraft>()
            .ToTable(t => t.HasCheckConstraint(
                "CK_CONTRACT_DRAFTS_ONE_CONTRACT",
                "([PurchaseContractKey] IS NULL AND [SalesContractKey] IS NOT NULL) " +
                "OR ([PurchaseContractKey] IS NOT NULL AND [SalesContractKey] IS NULL)"));

        // O webhook do provedor procura a minuta pelo id externo: único enquanto preenchido.
        modelBuilder.Entity<ContractDraft>()
            .HasIndex(x => x.ExternalDocumentId)
            .IsUnique()
            .HasFilter("[ExternalDocumentId] IS NOT NULL");

        // Sequência é por contrato; o índice cobre os dois lados porque a outra FK é nula (duas
        // linhas só colidem quando as DUAS colunas batem — a que está sempre nula não atrapalha).
        // HasFilter(null) explícito pisa na convenção do provider SqlServer, que sem isso
        // filtraria "IS NOT NULL AND IS NOT NULL" nas duas FKs — e como o check constraint garante
        // que só uma delas é preenchida por vez, esse filtro automático nunca casaria com nenhuma
        // linha, e a trave de sequência duplicada viraria letra morta.
        modelBuilder.Entity<ContractDraft>()
            .HasIndex(x => new { x.PurchaseContractKey, x.SalesContractKey, x.Sequence })
            .IsUnique()
            .HasFilter(null);

        modelBuilder.Entity<ContractDraftSigner>()
            .HasOne(x => x.Draft).WithMany(x => x.Signers)
            .HasForeignKey(x => x.DraftKey).OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<CompanySignatory>()
            .HasOne(x => x.Branch).WithMany()
            .HasForeignKey(x => x.BranchCode).OnDelete(DeleteBehavior.NoAction);

        // A TRAVA DE IDEMPOTÊNCIA. Dois cliques em "Aprovar" gerariam dois provisórios
        // idênticos, e ninguém perceberia até o mês fechar com o dobro. Filtrado por
        // Provisional porque dois ADIANTAMENTOS no mesmo contrato são legítimos, e por
        // <> Canceled porque cancelar precisa LIBERAR a origem para a reabertura regenerar —
        // mesmo desenho do índice de PurchaseInvoice.ChaveNFe.
        modelBuilder.Entity<FinancialDocument>()
            .HasIndex(x => new { x.OriginType, x.OriginKey }, "IX_FINANCIAL_DOCUMENTS_ProvisionalOrigin")
            .IsUnique()
            .HasFilter($"[Nature] = {(int)FinancialDocumentNature.Provisional} " +
                       $"AND [Status] <> {(int)FinancialDocumentStatus.Canceled} " +
                       "AND [OriginKey] IS NOT NULL");

        // Par do índice acima para o firme e a devolução: um título ativo por vínculo de conciliação. Também cobre o
        // título a receber do washout (Firm, origem própria), que já é um por washout.
        modelBuilder.Entity<FinancialDocument>()
            // Spec 2026-10-15: o firme a receber é por linha × CONTRATO (a realocação desmembra), então o contrato de venda
            // entra na chave. Na compra ele é sempre NULL, e o índice único do SQL Server trata NULLs como iguais: a
            // unicidade da compra não muda.
            .HasIndex(x => new { x.OriginType, x.OriginKey, x.SalesContractKey }, "IX_FINANCIAL_DOCUMENTS_FirmOrigin")
            .IsUnique()
            .HasFilter($"[Nature] IN ({(int)FinancialDocumentNature.Firm}, {(int)FinancialDocumentNature.PurchaseReturn}, {(int)FinancialDocumentNature.SalesReturn}) " +
                       $"AND [Status] <> {(int)FinancialDocumentStatus.Canceled} " +
                       "AND [OriginKey] IS NOT NULL " +
                       // Outra compra, saída sem contrato e CT-e: N parcelas com o mesmo OriginKey — a idempotência é do serviço.
                       // Índice filtrado não aceita NOT IN (erro 102 no SQL Server): use <> encadeado.
                       $"AND [OriginType] <> {(int)FinancialDocumentOrigin.OtherPurchaseInvoice} AND [OriginType] <> {(int)FinancialDocumentOrigin.SalesInvoiceNoContract} " +
                       $"AND [OriginType] <> {(int)FinancialDocumentOrigin.TransportDocument} " +
                       // Fatura de frete: N parcelas com o mesmo OriginKey (chave da fatura).
                       $"AND [OriginType] <> {(int)FinancialDocumentOrigin.FreightInvoice}");

        // Outra compra: o índice acima a exclui (N parcelas e N retenções por documento), então a rede de segurança da
        // confirmação idempotente é esta chave: documento × parcela × tributo. Título cancelado libera a chave.
        modelBuilder.Entity<FinancialDocument>()
            .HasIndex(x => new { x.OriginType, x.OriginKey, x.InstallmentNumber, x.WithholdingTaxType }, "IX_FINANCIAL_DOCUMENTS_OtherPurchaseOrigin")
            .IsUnique()
            .HasFilter($"[OriginType] IN ({(int)FinancialDocumentOrigin.OtherPurchaseInvoice}, {(int)FinancialDocumentOrigin.SalesInvoiceNoContract}) " +
                       $"AND [Status] <> {(int)FinancialDocumentStatus.Canceled}");

        // Impede estornar a mesma baixa duas vezes.
        modelBuilder.Entity<FinancialSettlement>()
            .HasIndex(x => x.ReversedSettlementKey)
            .IsUnique()
            .HasFilter("[ReversedSettlementKey] IS NOT NULL");

        // Reconciliação de conta: no máximo UMA aberta por conta. O serviço já recusa; o índice é a trava do duplo clique.
        modelBuilder.Entity<FinancialAccountReconciliation>()
            .HasIndex(x => x.FinancialAccountCode, "IX_FINANCIAL_ACCOUNT_RECONCILIATIONS_OpenPerAccount")
            .IsUnique()
            .HasFilter($"[Status] = {(int)FinancialAccountReconciliationStatus.Open}");

        // Conferência de Saldo de Armazém: no máximo UMA em aberto (Rascunho/Em aprovação) por
        // armazém+produto. O serviço já recusa; o índice é a trava contra caminho novo.
        modelBuilder.Entity<WarehouseReconciliation>()
            .HasIndex(x => new { x.WarehouseCode, x.ItemCode }, "IX_WAREHOUSE_RECONCILIATIONS_OpenPerWarehouseItem")
            .IsUnique()
            .HasFilter($"[Status] IN ({(int)WarehouseReconciliationStatus.Draft}, " +
                       $"{(int)WarehouseReconciliationStatus.InApproval})");

        // Motivo em uso não se apaga (o serviço desativa); Restrict impede também no banco.
        modelBuilder.Entity<WarehouseReconciliation>()
            .HasOne(x => x.Reason)
            .WithMany()
            .HasForeignKey(x => x.ReasonKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<WarehouseReconciliation>()
            .HasMany(x => x.Attachments)
            .WithOne(x => x.WarehouseReconciliation)
            .HasForeignKey(x => x.WarehouseReconciliationKey)
            .OnDelete(DeleteBehavior.Cascade);

        // Distribuição da perda (GAC-1164 §9). Uma linha por liberação; apagar a conferência leva as
        // linhas, mas a liberação não pode sumir debaixo de uma distribuição (Restrict).
        modelBuilder.Entity<WarehouseReconciliation>()
            .HasMany(x => x.Releases)
            .WithOne(x => x.WarehouseReconciliation)
            .HasForeignKey(x => x.WarehouseReconciliationKey)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<WarehouseReconciliationRelease>()
            .HasOne(x => x.ShipmentRelease)
            .WithMany()
            .HasForeignKey(x => x.ShipmentReleaseKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<WarehouseReconciliationRelease>()
            .HasIndex(x => new { x.WarehouseReconciliationKey, x.ShipmentReleaseKey })
            .IsUnique();

        modelBuilder.Entity<WarehouseReconciliationReason>()
            .HasIndex(x => x.Code)
            .IsUnique();

        // GAC-1177: documento da troca de liberação (estorno na origem + Expedição nova no
        // destino). Nove FKs escalares, nenhuma com navigation property nem coleção inversa —
        // ver o <remarks> de ShippingReleaseChange e de StorageTransaction.ReplacedBy…/…Key.
        // HasOne<TPrincipal>() sem seletor de navegação é o jeito de configurar a relação sem
        // exigir uma propriedade de navegação na entidade dependente.
        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<ShipmentLoad>().WithMany()
            .HasForeignKey(x => x.ShipmentLoadKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.OriginalSalesStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.OriginalPurchaseStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.ReturnSalesStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.ReturnPurchaseStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.NewSalesStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.NewPurchaseStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<ShipmentRelease>().WithMany()
            .HasForeignKey(x => x.SourceShipmentReleaseKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<ShippingReleaseChange>()
            .HasOne<ShipmentRelease>().WithMany()
            .HasForeignKey(x => x.TargetShipmentReleaseKey)
            .OnDelete(DeleteBehavior.NoAction);

        // StorageTransaction aponta o documento da troca nas duas direções: ReplacedBy… é o
        // romaneio que SAIU da carga por ter sido trocado; ShippingReleaseChangeKey é o
        // romaneio (estorno ou novo) que a troca GEROU. Sem navegação nas duas, pelo mesmo
        // motivo do bloco acima.
        modelBuilder.Entity<StorageTransaction>()
            .HasOne<ShippingReleaseChange>().WithMany()
            .HasForeignKey(x => x.ReplacedByShippingReleaseChangeKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<StorageTransaction>()
            .HasOne<ShippingReleaseChange>().WithMany()
            .HasForeignKey(x => x.ShippingReleaseChangeKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Troca de fornecedor/armazém do romaneio de compra: três FKs para StorageTransaction e
        // uma para o contrato, todas NoAction (várias rotas de cascata para a mesma tabela).
        modelBuilder.Entity<PurchaseTransactionChange>()
            .HasOne(x => x.OriginalStorageTransaction).WithMany()
            .HasForeignKey(x => x.OriginalStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<PurchaseTransactionChange>()
            .HasOne(x => x.ReturnStorageTransaction).WithMany()
            .HasForeignKey(x => x.ReturnStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<PurchaseTransactionChange>()
            .HasOne(x => x.NewStorageTransaction).WithMany()
            .HasForeignKey(x => x.NewStorageTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<PurchaseTransactionChange>()
            .HasOne<PurchaseContract>().WithMany()
            .HasForeignKey(x => x.PurchaseContractKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<StorageTransaction>()
            .HasOne<PurchaseTransactionChange>().WithMany()
            .HasForeignKey(x => x.PurchaseTransactionChangeKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Royalties (ITS): o ID do ITS é único entre baixas ATIVAS — cancelar libera o número.
        modelBuilder.Entity<RoyaltyWriteOff>()
            .HasIndex(x => x.ItsId)
            .IsUnique()
            .HasFilter($"[Status] = {(int)RoyaltyWriteOffStatus.Active}");

        modelBuilder.Entity<RoyaltyWriteOff>()
            .HasMany(x => x.Lines)
            .WithOne(x => x.RoyaltyWriteOff)
            .HasForeignKey(x => x.RoyaltyWriteOffKey)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<RoyaltyWriteOffLine>()
            .HasOne(x => x.StorageTransaction)
            .WithMany()
            .HasForeignKey(x => x.StorageTransactionKey)
            .OnDelete(DeleteBehavior.Restrict);

        // O saldo a baixar é SUM(Weight) por romaneio: índice de cobertura.
        modelBuilder.Entity<RoyaltyWriteOffLine>()
            .HasIndex(x => x.StorageTransactionKey)
            .IncludeProperties(x => x.Weight);

        // Remessa para depósito (spec 2026-10-10 §2). Restrict como as vizinhas: nada some em cascata — quem apaga
        // a reconciliação é o cancelamento/exclusão do retorno, no serviço.
        modelBuilder.Entity<SalesInvoice>()
            .HasOne(x => x.ShipmentRelease)
            .WithMany()
            .HasForeignKey(x => x.ShipmentReleaseKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<StorageReturnReconciliation>()
            .HasOne(x => x.PurchaseInvoice)
            .WithMany()
            .HasForeignKey(x => x.PurchaseInvoiceKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<StorageReturnReconciliation>()
            .HasOne(x => x.StorageTransaction)
            .WithMany()
            .HasForeignKey(x => x.StorageTransactionKey)
            .OnDelete(DeleteBehavior.Restrict);

        // Romaneio inteiro, no máximo um retorno (D3).
        modelBuilder.Entity<StorageReturnReconciliation>()
            .HasIndex(x => x.StorageTransactionKey)
            .IsUnique();

        // Conciliação fiscal de compras (spec 2026-10-13): NF do fornecedor × romaneio, sem efeito em saldo. A limpeza
        // (NF cancelada/excluída, linha removida, romaneio cancelado) é do PurchaseFiscalReconciliationCleanupInterceptor.
        modelBuilder.Entity<PurchaseFiscalReconciliation>()
            .HasOne(x => x.PurchaseInvoiceItem)
            .WithMany()
            .HasForeignKey(x => x.PurchaseInvoiceItemKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseFiscalReconciliation>()
            .HasOne(x => x.StorageTransaction)
            .WithMany()
            .HasForeignKey(x => x.StorageTransactionKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<PurchaseFiscalReconciliation>()
            .HasIndex(x => new { x.PurchaseInvoiceItemKey, x.StorageTransactionKey })
            .IsUnique();

        // Troca nota: o romaneio de quebra/sobra de descarga aponta o item conferido e a Expedição
        // acertada. Sem navegação (não entra no EDM) e NoAction, como todo o projeto — excluir nota,
        // item ou Expedição com romaneio ativo é barrado por PurchaseDischargeGuards.
        modelBuilder.Entity<StorageTransaction>()
            .HasOne<SalesInvoiceItem>().WithMany()
            .HasForeignKey(x => x.DischargeSalesInvoiceItemKey)
            .OnDelete(DeleteBehavior.NoAction);

        modelBuilder.Entity<StorageTransaction>()
            .HasOne<ShippingTransaction>().WithMany()
            .HasForeignKey(x => x.DischargeShippingTransactionKey)
            .OnDelete(DeleteBehavior.NoAction);

        // Notas de custódia em armazém próprio (spec 2026-10-12 §3.3). Sem navegação (não entra no EDM) e Restrict: o
        // romaneio com nota vinculada não some — o estorno é barrado pela StorageCustodyGuard antes.
        modelBuilder.Entity<PurchaseInvoice>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.CustodyStorageTransactionKey)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<SalesInvoice>()
            .HasOne<StorageTransaction>().WithMany()
            .HasForeignKey(x => x.CustodyStorageTransactionKey)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
    