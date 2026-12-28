using SiagroB1.Application.Services.FreightInvoices;
using SiagroB1.Application.Services.FreightOrders;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Dtos.Common;
using SiagroB1.Domain.Dtos.Email;
using SiagroB1.Domain.Dtos.Nfe;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Entities.Common;
using SiagroB1.Domain.Models;

namespace SiagroB1.Web.ODataConfig;

public static class ODataConfigurations
{
    public static void ConfigureODataEntities(this ODataConventionModelBuilder modelBuilder)
    {
        modelBuilder.EntitySet<Company>("Companies");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketInstrument>("MarketInstruments");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketDestination>("MarketDestinations");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketFreightRate>("MarketFreightRates");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketPriceTable>("MarketPriceTables");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketPriceTableLine>("MarketPriceTableLines");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketTradeTicket>("MarketTradeTickets");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketCounterparty>("MarketCounterparties");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketCounterpartyAccount>("MarketCounterpartyAccounts");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketBrokerStatement>("MarketBrokerStatements");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketFuturesTrade>("MarketFuturesTrades");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketFuturesMatch>("MarketFuturesMatches");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketFxHedge>("MarketFxHedges");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketEfp>("MarketEfps");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketCommodity>("MarketCommodities");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketCommodityItem>("MarketCommodityItems");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketCommodityMonth>("MarketCommodityMonths");
        modelBuilder.EntitySet<SiagroB1.Domain.Entities.Market.MarketExposureLimit>("MarketExposureLimits");
        modelBuilder.EntitySet<Branch>("Branchs");
        modelBuilder.EntitySet<ProcessingService>("ProcessingServices");
        modelBuilder.EntitySet<QualityAttrib>("QualityAttribs");
        modelBuilder.EntitySet<ProcessingCost>("ProcessingCosts");
        modelBuilder.EntitySet<ProcessingCostDryingParameter>("ProcessingCostDryingParameters");
        modelBuilder.EntitySet<ProcessingCostDryingDetail>("ProcessingCostDryingDetails");
        modelBuilder.EntitySet<ProcessingCostQualityParameter>("ProcessingCostQualityParameters");
        modelBuilder.EntitySet<ProcessingCostServiceDetail>("ProcessingCostServiceDetails");
        modelBuilder.EntitySet<WarehouseModel>("Warehouses");
        modelBuilder.EntitySet<HarvestSeason>("HarvestSeasons");
        modelBuilder.EntitySet<TruckDriver>("TruckDrivers");
        modelBuilder.EntitySet<State>("States");
        modelBuilder.EntitySet<Truck>("Trucks");

        // Conjunto de veículos (só STANDALONE): leitura pelo entity set; gravação pela ação, que
        // substitui a lista de reboques de uma vez (o PATCH não faz isso).
        modelBuilder.EntitySet<TruckCombination>("TruckCombinations");
        var truckCombinationsSave = modelBuilder.Action("TruckCombinationsSave");
        truckCombinationsSave.Parameter<string>("Code");
        truckCombinationsSave.Parameter<string>("Description");
        truckCombinationsSave.Parameter<string>("TractionTruckCode");
        truckCombinationsSave.Parameter<string>("DefaultDriverCode").Optional();
        truckCombinationsSave.Parameter<bool>("Inactive");
        truckCombinationsSave.Parameter<bool>("IsNew");
        truckCombinationsSave.CollectionParameter<string>("TrailerCodes");
        truckCombinationsSave.Returns<string>();

        // Configuração de transporte da filial (seção "Transportadora", só STANDALONE). A senha da AT&M
        // só entra; enums vão como int nos parâmetros (0 = sem responsável pelo seguro).
        var branchTransportSettingsGet = modelBuilder.Function("BranchTransportSettingsGet");
        branchTransportSettingsGet.Parameter<string>("BranchCode");
        branchTransportSettingsGet.Returns<BranchTransportSettingsModel>();

        var branchTransportSettingsSave = modelBuilder.Action("BranchTransportSettingsSave");
        branchTransportSettingsSave.Parameter<string>("BranchCode");
        branchTransportSettingsSave.Parameter<string>("CompanyRntrc").Optional();
        branchTransportSettingsSave.Parameter<int>("InsuranceResponsible");
        branchTransportSettingsSave.Parameter<string>("InsurerTaxId").Optional();
        branchTransportSettingsSave.Parameter<string>("InsurerName").Optional();
        branchTransportSettingsSave.Parameter<string>("PolicyNumber").Optional();
        branchTransportSettingsSave.Parameter<bool>("AverbaEnabled");
        branchTransportSettingsSave.Parameter<string>("AverbaUser").Optional();
        branchTransportSettingsSave.Parameter<string>("AverbaPassword").Optional();
        branchTransportSettingsSave.Parameter<string>("AverbaCode").Optional();
        branchTransportSettingsSave.Parameter<int>("AverbaEnvironment");
        branchTransportSettingsSave.Returns<BranchTransportSettingsModel>();

        // Configuração do CT-e por filial (só STANDALONE).
        var branchCteSettingsGet = modelBuilder.Function("BranchCteSettingsGet");
        branchCteSettingsGet.Parameter<string>("BranchCode");
        branchCteSettingsGet.Returns<BranchCteSettingsModel>();

        var branchCteSettingsSave = modelBuilder.Action("BranchCteSettingsSave");
        branchCteSettingsSave.Parameter<string>("BranchCode");
        branchCteSettingsSave.Parameter<bool>("Enabled");
        branchCteSettingsSave.Parameter<int>("Environment");
        branchCteSettingsSave.Parameter<int>("DefaultSeries");
        branchCteSettingsSave.Parameter<string>("DefaultQuantityUnit");
        branchCteSettingsSave.CollectionParameter<int>("Series");
        branchCteSettingsSave.CollectionParameter<string>("Descriptions");
        branchCteSettingsSave.CollectionParameter<int>("NextNumbers");
        branchCteSettingsSave.Returns<BranchCteSettingsModel>();

        // Configuração do MDF-e por filial (só STANDALONE).
        var branchMdfeSettingsGet = modelBuilder.Function("BranchMdfeSettingsGet");
        branchMdfeSettingsGet.Parameter<string>("BranchCode");
        branchMdfeSettingsGet.Returns<BranchMdfeSettingsModel>();

        var branchMdfeSettingsSave = modelBuilder.Action("BranchMdfeSettingsSave");
        branchMdfeSettingsSave.Parameter<string>("BranchCode");
        branchMdfeSettingsSave.Parameter<bool>("Enabled");
        branchMdfeSettingsSave.Parameter<int>("Environment");
        branchMdfeSettingsSave.Parameter<int>("DefaultSeries");
        branchMdfeSettingsSave.Parameter<string>("DefaultCargoType");
        branchMdfeSettingsSave.Parameter<bool>("RequiresCiot");
        branchMdfeSettingsSave.CollectionParameter<int>("Series");
        branchMdfeSettingsSave.CollectionParameter<string>("Descriptions");
        branchMdfeSettingsSave.CollectionParameter<int>("NextNumbers");
        branchMdfeSettingsSave.Returns<BranchMdfeSettingsModel>();

        // Ordem de frete (só STANDALONE): leitura pelo entity set; gravação, encerramento, cancelamento e CT-e por ações.
        modelBuilder.EntitySet<FreightOrder>("FreightOrders");
        modelBuilder.ComplexType<FreightOrderSaveModel>();
        var freightOrdersSave = modelBuilder.Action("FreightOrdersSave");
        freightOrdersSave.Parameter<FreightOrderSaveModel>("Model");
        freightOrdersSave.ReturnsFromEntitySet<FreightOrder>("FreightOrders");
        modelBuilder.Action("FreightOrdersClose").Parameter<string>("Key");
        modelBuilder.Action("FreightOrdersCancel").Parameter<string>("Key");
        var freightOrdersCreateCte = modelBuilder.Action("FreightOrdersCreateCte");
        freightOrdersCreateCte.Parameter<string>("Key");
        freightOrdersCreateCte.Returns<string>();

        // Fatura de frete (só STANDALONE): leitura pelo entity set (com $expand=Items); gravação, emissão, cancelamento e
        // geração em lote por ações. Datas da função/lote vão como texto yyyy-MM-dd ('' = sem filtro).
        // Os títulos gerados: FinancialDocuments?$filter=OriginType eq 'FreightInvoice' and OriginKey eq <guid>.
        modelBuilder.EntitySet<FreightInvoice>("FreightInvoices");
        modelBuilder.ComplexType<FreightInvoiceSaveRequest>();
        modelBuilder.ComplexType<FreightInvoiceEligibleCte>();
        modelBuilder.ComplexType<FreightInvoiceBatchResult>();
        var freightInvoiceEligibleCtes = modelBuilder.Function("FreightInvoiceEligibleCtes");
        freightInvoiceEligibleCtes.Parameter<string>("BranchCode");
        freightInvoiceEligibleCtes.Parameter<string>("TakerCardCode");
        freightInvoiceEligibleCtes.Parameter<string>("From");
        freightInvoiceEligibleCtes.Parameter<string>("To");
        freightInvoiceEligibleCtes.ReturnsCollection<FreightInvoiceEligibleCte>();
        var freightInvoicesSave = modelBuilder.Action("FreightInvoicesSave");
        freightInvoicesSave.Parameter<FreightInvoiceSaveRequest>("Model");
        freightInvoicesSave.ReturnsFromEntitySet<FreightInvoice>("FreightInvoices");
        modelBuilder.Action("FreightInvoicesIssue").Parameter<string>("Key");
        modelBuilder.Action("FreightInvoicesCancel").Parameter<string>("Key");
        var freightInvoicesBatchCreate = modelBuilder.Action("FreightInvoicesBatchCreate");
        freightInvoicesBatchCreate.Parameter<string>("BranchCode");
        freightInvoicesBatchCreate.Parameter<string>("From");
        freightInvoicesBatchCreate.Parameter<string>("To");
        freightInvoicesBatchCreate.Parameter<string>("TakerCardCode").Optional();
        freightInvoicesBatchCreate.Parameter<bool>("Issue");
        freightInvoicesBatchCreate.Returns<FreightInvoiceBatchResult>();

        // MDF-e (só STANDALONE): entity set só leitura; inclusão a partir dos CT-e, gravação e exclusão por ações.
        modelBuilder.EntitySet<TransportManifest>("TransportManifests");
        modelBuilder.ComplexType<TransportManifestSaveModel>();
        var mdfeEligibleCtes = modelBuilder.Function("MdfeEligibleCtes");
        mdfeEligibleCtes.Parameter<string>("BranchCode");
        mdfeEligibleCtes.ReturnsCollectionFromEntitySet<TransportDocument>("TransportDocuments");
        var transportManifestsCreateFromCtes = modelBuilder.Action("TransportManifestsCreateFromCtes");
        transportManifestsCreateFromCtes.Parameter<string>("BranchCode");
        transportManifestsCreateFromCtes.CollectionParameter<string>("CteKeys");
        transportManifestsCreateFromCtes.Returns<string>();
        var transportManifestsSave = modelBuilder.Action("TransportManifestsSave");
        transportManifestsSave.Parameter<string>("Key");
        transportManifestsSave.Parameter<TransportManifestSaveModel>("Model");
        transportManifestsSave.ReturnsCollection<string>();
        var transportManifestsDelete = modelBuilder.Action("TransportManifestsDelete");
        transportManifestsDelete.Parameter<string>("Key");
        modelBuilder.Action("TransportManifestsConfirm").Parameter<string>("Key");
        modelBuilder.Action("TransportManifestsReopen").Parameter<string>("Key");
        modelBuilder.Action("TransportManifestsDiscardNumber").Parameter<string>("Key");
        var transportManifestsTransmit = modelBuilder.Action("TransportManifestsTransmit");
        transportManifestsTransmit.Parameter<string>("Key");
        transportManifestsTransmit.Returns<NfeServiceStatusDto>();
        var transportManifestsConsult = modelBuilder.Action("TransportManifestsConsult");
        transportManifestsConsult.Parameter<string>("Key");
        transportManifestsConsult.Returns<NfeServiceStatusDto>();
        var transportManifestsClose = modelBuilder.Action("TransportManifestsClose");
        transportManifestsClose.Parameter<string>("Key");
        // ClosedOn como string "yyyy-MM-dd" de propósito: Edm.Date em parâmetro de action já devolveu 400 (ver DischargeDate).
        transportManifestsClose.Parameter<string>("ClosedOn").Optional();
        transportManifestsClose.Parameter<string>("UfCode").Optional();
        transportManifestsClose.Parameter<string>("CityIbge").Optional();
        transportManifestsClose.Returns<NfeServiceStatusDto>();
        modelBuilder.ComplexType<SiagroB1.Application.Services.Mdfe.MdfeCloseBatchItem>();
        var transportManifestsCloseBatch = modelBuilder.Action("TransportManifestsCloseBatch");
        transportManifestsCloseBatch.CollectionParameter<string>("Keys");
        transportManifestsCloseBatch.Parameter<string>("ClosedOn").Optional();
        transportManifestsCloseBatch.ReturnsCollection<SiagroB1.Application.Services.Mdfe.MdfeCloseBatchItem>();
        var transportManifestsXmlZip = modelBuilder.Action("TransportManifestsXmlZip");
        transportManifestsXmlZip.CollectionParameter<string>("Keys");
        var transportManifestsIncludeDriver = modelBuilder.Action("TransportManifestsIncludeDriver");
        transportManifestsIncludeDriver.Parameter<string>("Key");
        transportManifestsIncludeDriver.Parameter<string>("Cpf");
        transportManifestsIncludeDriver.Parameter<string>("Name");
        transportManifestsIncludeDriver.Returns<NfeServiceStatusDto>();
        var transportManifestsCancel = modelBuilder.Action("TransportManifestsCancel");
        transportManifestsCancel.Parameter<string>("Key");
        transportManifestsCancel.Parameter<string>("Justification");
        transportManifestsCancel.Returns<NfeServiceStatusDto>();
        var transportManifestsXml = modelBuilder.Function("TransportManifestsXml");
        transportManifestsXml.Parameter<Guid>("Key");
        transportManifestsXml.Returns<IActionResult>();

        // Vínculo CT-e -> MDF-e (MDF-e ativo ou o último); sem MDF-e a resposta é 204.
        modelBuilder.ComplexType<SiagroB1.Application.Services.Mdfe.CteManifestLink>();
        var transportDocumentsManifest = modelBuilder.Function("TransportDocumentsManifest");
        transportDocumentsManifest.Parameter<Guid>("Key");
        transportDocumentsManifest.Returns<SiagroB1.Application.Services.Mdfe.CteManifestLink>();

        // MDF-e não encerrados na SEFAZ da filial, cruzados com os do sistema (Status = mesmo enum do TransportManifest).
        modelBuilder.ComplexType<SiagroB1.Application.Services.Mdfe.MdfeNotClosedItem>();
        var mdfeNotClosed = modelBuilder.Function("MdfeNotClosed");
        mdfeNotClosed.Parameter<string>("BranchCode");
        mdfeNotClosed.ReturnsCollection<SiagroB1.Application.Services.Mdfe.MdfeNotClosedItem>();

        // CT-e (só STANDALONE): leitura pelo entity set (com $expand dos filhos); gravação, importação do XML da
        // NF-e e exclusão por ações. Listas de filhos vão em coleções paralelas; valores decimais como Double.
        modelBuilder.EntitySet<TransportDocument>("TransportDocuments");
        modelBuilder.ComplexType<SiagroB1.Application.Services.Cte.TransportDocumentSaveResult>();

        var transportDocumentsSave = modelBuilder.Action("TransportDocumentsSave");
        transportDocumentsSave.Parameter<string>("Key").Optional();
        transportDocumentsSave.Parameter<string>("BranchCode");
        transportDocumentsSave.Parameter<int>("Series");
        transportDocumentsSave.Parameter<int?>("UsageCode").Optional();
        transportDocumentsSave.Parameter<int>("TakerRole");
        transportDocumentsSave.CollectionParameter<int>("PartyRoles");
        transportDocumentsSave.CollectionParameter<string>("PartyCardCodes");
        transportDocumentsSave.CollectionParameter<string>("PartyAddressNames").Optional();
        transportDocumentsSave.Parameter<string>("StartMunicipalityCode").Optional();
        transportDocumentsSave.Parameter<string>("EndMunicipalityCode").Optional();
        transportDocumentsSave.CollectionParameter<string>("NfeKeys");
        transportDocumentsSave.Parameter<string>("PredominantProduct").Optional();
        transportDocumentsSave.Parameter<double>("CargoValue");
        transportDocumentsSave.CollectionParameter<string>("QuantityUnits");
        transportDocumentsSave.CollectionParameter<string>("QuantityMeasureTypes");
        transportDocumentsSave.CollectionParameter<double>("QuantityValues");
        transportDocumentsSave.CollectionParameter<string>("ComponentNames");
        transportDocumentsSave.CollectionParameter<double>("ComponentValues");
        transportDocumentsSave.Parameter<string>("TruckCombinationCode").Optional();
        transportDocumentsSave.Parameter<string>("TractionPlate").Optional();
        transportDocumentsSave.Parameter<string>("DriverCpf").Optional();
        transportDocumentsSave.Parameter<string>("InsuranceResponsible").Optional();
        transportDocumentsSave.Parameter<string>("InsurerTaxId").Optional();
        transportDocumentsSave.Parameter<string>("InsurerName").Optional();
        transportDocumentsSave.Parameter<string>("PolicyNumber").Optional();
        transportDocumentsSave.Parameter<bool>("Tracked");
        transportDocumentsSave.Parameter<bool>("OwnTransport");
        transportDocumentsSave.Parameter<string>("Observation").Optional();
        transportDocumentsSave.Parameter<string>("CostCenterCode").Optional();
        transportDocumentsSave.Parameter<string>("AccountingItemCode").Optional();
        transportDocumentsSave.Parameter<string>("DistributionRuleCode").Optional();
        transportDocumentsSave.Parameter<int?>("PaymentConditionCode").Optional();
        transportDocumentsSave.Parameter<string>("FreightOrderKey").Optional();
        transportDocumentsSave.Returns<SiagroB1.Application.Services.Cte.TransportDocumentSaveResult>();

        var transportDocumentsImportNfe = modelBuilder.Action("TransportDocumentsImportNfe");
        transportDocumentsImportNfe.Parameter<string>("Key").Optional();
        transportDocumentsImportNfe.Parameter<string>("BranchCode");
        transportDocumentsImportNfe.CollectionParameter<string>("Xmls");
        transportDocumentsImportNfe.Returns<Guid>();

        var transportDocumentsDelete = modelBuilder.Action("TransportDocumentsDelete");
        transportDocumentsDelete.Parameter<string>("Key");

        var transportDocumentsConfirm = modelBuilder.Action("TransportDocumentsConfirm");
        transportDocumentsConfirm.Parameter<string>("Key");

        var transportDocumentsReopen = modelBuilder.Action("TransportDocumentsReopen");
        transportDocumentsReopen.Parameter<string>("Key");

        var transportDocumentsDiscardNumber = modelBuilder.Action("TransportDocumentsDiscardNumber");
        transportDocumentsDiscardNumber.Parameter<string>("Key");
        transportDocumentsDiscardNumber.Parameter<string>("Reason");

        var transportDocumentsTransmit = modelBuilder.Action("TransportDocumentsTransmit");
        transportDocumentsTransmit.Parameter<string>("Key");
        transportDocumentsTransmit.Returns<NfeServiceStatusDto>();

        var transportDocumentsConsult = modelBuilder.Action("TransportDocumentsConsult");
        transportDocumentsConsult.Parameter<string>("Key");
        transportDocumentsConsult.Returns<NfeServiceStatusDto>();

        var transportDocumentsCancel = modelBuilder.Action("TransportDocumentsCancel");
        transportDocumentsCancel.Parameter<string>("Key");
        transportDocumentsCancel.Parameter<string>("Justification");
        transportDocumentsCancel.Returns<NfeServiceStatusDto>();

        var transportDocumentsEndorse = modelBuilder.Action("TransportDocumentsEndorse");
        transportDocumentsEndorse.Parameter<string>("Key");
        transportDocumentsEndorse.Returns<AverbaTestResult>();

        var transportDocumentsTransmitBatch = modelBuilder.Action("TransportDocumentsTransmitBatch");
        transportDocumentsTransmitBatch.CollectionParameter<string>("Keys");
        transportDocumentsTransmitBatch.Returns<int>();

        var transportDocumentsEndorseBatch = modelBuilder.Action("TransportDocumentsEndorseBatch");
        transportDocumentsEndorseBatch.CollectionParameter<string>("Keys");
        transportDocumentsEndorseBatch.Returns<int>();

        var transportDocumentsXmlBatch = modelBuilder.Action("TransportDocumentsXmlBatch");
        transportDocumentsXmlBatch.CollectionParameter<string>("Keys");

        var transportDocumentsGenerateTitle = modelBuilder.Action("TransportDocumentsGenerateTitle");
        transportDocumentsGenerateTitle.Parameter<string>("Key");
        transportDocumentsGenerateTitle.Returns<string>();

        var transportDocumentsResendEndorsementCancellation = modelBuilder.Action("TransportDocumentsResendEndorsementCancellation");
        transportDocumentsResendEndorsementCancellation.Parameter<string>("Key");
        transportDocumentsResendEndorsementCancellation.Returns<AverbaTestResult>();

        var transportDocumentsSendCorrection = modelBuilder.Action("TransportDocumentsSendCorrection");
        transportDocumentsSendCorrection.Parameter<string>("Key");
        transportDocumentsSendCorrection.CollectionParameter<string>("Groups");
        transportDocumentsSendCorrection.CollectionParameter<string>("Fields");
        transportDocumentsSendCorrection.CollectionParameter<string>("Values");
        transportDocumentsSendCorrection.Returns<NfeServiceStatusDto>();

        // Lista de números a inutilizar: só leitura; a inutilização é a ação.
        modelBuilder.EntitySet<CteNumberToVoid>("CteNumbersToVoid");
        var cteNumbersVoid = modelBuilder.Action("CteNumbersVoid");
        cteNumbersVoid.Parameter<string>("BranchCode");
        cteNumbersVoid.Parameter<int>("Series");
        cteNumbersVoid.Parameter<int>("From");
        cteNumbersVoid.Parameter<int>("To");
        cteNumbersVoid.Parameter<string>("Justification");
        cteNumbersVoid.Returns<NfeServiceStatusDto>();

        var transportDocumentsXml = modelBuilder.Function("TransportDocumentsXml");
        transportDocumentsXml.Parameter<Guid>("Key");
        transportDocumentsXml.Returns<IActionResult>();

        var branchTransportSettingsTestAverba = modelBuilder.Action("BranchTransportSettingsTestAverba");
        branchTransportSettingsTestAverba.Parameter<string>("BranchCode");
        branchTransportSettingsTestAverba.Parameter<string>("AverbaUser").Optional();
        branchTransportSettingsTestAverba.Parameter<string>("AverbaPassword").Optional();
        branchTransportSettingsTestAverba.Parameter<string>("AverbaCode").Optional();
        branchTransportSettingsTestAverba.Parameter<int>("AverbaEnvironment");
        branchTransportSettingsTestAverba.Returns<AverbaTestResult>();
        modelBuilder.EntitySet<PurchaseContractPriceFixation>("PurchaseContractsPriceFixations");
        modelBuilder.EntitySet<PurchaseContractTax>("PurchaseContractsTaxes");
        modelBuilder.EntitySet<PurchaseContractBroker>("PurchaseContractsBrokers");
        modelBuilder.EntitySet<PurchaseContractQualityParameter>("PurchaseContractsQualityParameters");
        modelBuilder.EntitySet<PurchaseContractAllocation>("PurchaseContractsAllocations");
        modelBuilder.EntitySet<SalesContractAllocation>("SalesContractsAllocations");
        modelBuilder.EntitySet<PurchaseContractAttachment>("PurchaseContractsAttachments");

        modelBuilder.EntitySet<PurchaseContractChangeLog>("PurchaseContractsChangeLogs");
        modelBuilder.EntitySet<PurchaseContractComment>("PurchaseContractsComments");
        modelBuilder.EntitySet<PurchaseContractWashout>("PurchaseContractsWashouts");
        modelBuilder.EntitySet<SalesContractWashout>("SalesContractsWashouts");
        modelBuilder.EntitySet<Tax>("Taxes");
        // Histórico de NF-e do legado: somente leitura. HasXml é [NotMapped] (some do EDM) e a tela precisa dele.
        modelBuilder.EntitySet<LegacyNfe>("LegacyNfes");
        modelBuilder.EntitySet<LegacyNfeItem>("LegacyNfeItems");
        modelBuilder.EntitySet<LegacyNfeEvent>("LegacyNfeEvents");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(LegacyNfe))
            .AddProperty(typeof(LegacyNfe).GetProperty(nameof(LegacyNfe.HasXml)));
        modelBuilder.EntitySet<StorageAddress>("StorageAddresses");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(StorageAddress))
            .AddProperty(typeof(StorageAddress).GetProperty(nameof(StorageAddress.Balance)));
        modelBuilder.EntitySet<StorageTransaction>("StorageTransactions");
        // GAC-1216: alvo da navegação StorageTransaction.LoadLink (a carga do romaneio, lida de uma
        // view). Não tem controller: só é alcançado por $expand/$filter/$orderby a partir do romaneio.
        modelBuilder.EntitySet<StorageTransactionLoadLink>("StorageTransactionsLoadLinks");
        modelBuilder.EntitySet<StorageEntryTransaction>("StorageEntryTransactions");
        var royaltyBalances = modelBuilder.EntitySet<RoyaltyBalanceRow>("RoyaltyTransactionBalances");
        royaltyBalances.EntityType.HasKey(x => x.StorageTransactionKey);
        modelBuilder.EntitySet<RoyaltyWriteOff>("RoyaltyWriteOffs");
        modelBuilder.EntitySet<RoyaltyWriteOffLine>("RoyaltyWriteOffLines");
        modelBuilder.EntitySet<StorageTransactionQualityInspection>("StorageTransactionsQualityInspections");
        modelBuilder.EntitySet<LogisticRegion>("LogisticRegions");

        // dual-mode (SAPB1 lê de OPRC/OACT, STANDALONE das tabelas locais):
        // registra o Model, nunca a entidade.
        modelBuilder.EntitySet<CostCenterModel>("CostCenters");
        modelBuilder.EntitySet<AccountingItemModel>("AccountingItems");
        modelBuilder.EntitySet<DistributionRule>("DistributionRules");
        // Versões da regra: actions de topo (navegação dá 404 neste projeto); linhas em listas paralelas.
        var distributionRulesSaveVersion = modelBuilder.Action("DistributionRulesSaveVersion");
        distributionRulesSaveVersion.Parameter<string>("Code");
        distributionRulesSaveVersion.Parameter<DateOnly>("ValidFrom");
        distributionRulesSaveVersion.CollectionParameter<string>("LineCostCenterCodes");
        distributionRulesSaveVersion.CollectionParameter<string>("LineAccountingItemCodes");
        distributionRulesSaveVersion.CollectionParameter<double>("LinePercentages");
        var distributionRulesDeleteVersion = modelBuilder.Action("DistributionRulesDeleteVersion");
        distributionRulesDeleteVersion.Parameter<Guid>("VersionId");
        modelBuilder.EntitySet<LedgerAccountModel>("LedgerAccounts");
        // Calendário contábil: lista + actions de topo (gerar exercício, mudar a situação do mês).
        modelBuilder.EntitySet<AccountingPeriod>("AccountingPeriods");
        var accountingPeriodsGenerateYear = modelBuilder.Action("AccountingPeriodsGenerateYear");
        accountingPeriodsGenerateYear.Parameter<int>("Year");
        accountingPeriodsGenerateYear.ReturnsCollectionFromEntitySet<AccountingPeriod>("AccountingPeriods");
        var accountingPeriodsSetStatus = modelBuilder.Action("AccountingPeriodsSetStatus");
        accountingPeriodsSetStatus.Parameter<int>("Id");
        accountingPeriodsSetStatus.Parameter<int>("Status");
        accountingPeriodsSetStatus.Parameter<string>("Reason");
        accountingPeriodsSetStatus.ReturnsFromEntitySet<AccountingPeriod>("AccountingPeriods");
        // Configurações contábeis: linha única lida por função e gravada por action.
        modelBuilder.ComplexType<AccountingSettings>();
        modelBuilder.Function("AccountingSettingsGet").Returns<AccountingSettings>();
        var accountingSettingsSave = modelBuilder.Action("AccountingSettingsSave");
        accountingSettingsSave.Parameter<DateTime?>("CutoverDate");
        accountingSettingsSave.Parameter<string>("DefaultResultClosingAccountCode");
        accountingSettingsSave.Parameter<int>("ClosingFrequency");
        accountingSettingsSave.Returns<AccountingSettings>();
        // Parâmetros do SPED Fiscal por filial: lidos por função (branchCode) e gravados por action.
        modelBuilder.ComplexType<SpedFiscalSettings>();
        var spedFiscalSettingsGet = modelBuilder.Function("SpedFiscalSettingsGet");
        spedFiscalSettingsGet.Parameter<string>("branchCode");
        spedFiscalSettingsGet.Returns<SpedFiscalSettings>();
        var spedFiscalSettingsSave = modelBuilder.Action("SpedFiscalSettingsSave");
        spedFiscalSettingsSave.Parameter<string>("BranchCode");
        spedFiscalSettingsSave.Parameter<string>("Profile");
        spedFiscalSettingsSave.Parameter<int>("ActivityType");
        spedFiscalSettingsSave.Parameter<string>("AccountantName");
        spedFiscalSettingsSave.Parameter<string>("AccountantCpf");
        spedFiscalSettingsSave.Parameter<string>("AccountantCrc");
        spedFiscalSettingsSave.Parameter<string>("AccountantCnpj");
        spedFiscalSettingsSave.Parameter<string>("AccountantZipCode");
        spedFiscalSettingsSave.Parameter<string>("AccountantStreet");
        spedFiscalSettingsSave.Parameter<string>("AccountantNumber");
        spedFiscalSettingsSave.Parameter<string>("AccountantComplement");
        spedFiscalSettingsSave.Parameter<string>("AccountantDistrict");
        spedFiscalSettingsSave.Parameter<string>("AccountantPhone");
        spedFiscalSettingsSave.Parameter<string>("AccountantEmail");
        spedFiscalSettingsSave.Parameter<string>("AccountantMunicipalityCode");
        spedFiscalSettingsSave.Parameter<string>("IcmsRevenueCode");
        spedFiscalSettingsSave.Parameter<int>("IcmsDueDay");
        spedFiscalSettingsSave.Returns<SpedFiscalSettings>();
        // Parâmetros da ECD (SPED Contábil) por filial: função (branchCode) + action.
        modelBuilder.ComplexType<EcdSettings>();
        var ecdSettingsGet = modelBuilder.Function("EcdSettingsGet");
        ecdSettingsGet.Parameter<string>("branchCode");
        ecdSettingsGet.Returns<EcdSettings>();
        var ecdSettingsSave = modelBuilder.Action("EcdSettingsSave");
        ecdSettingsSave.Parameter<string>("BranchCode");
        ecdSettingsSave.Parameter<int>("BookNumber");
        ecdSettingsSave.Parameter<bool>("HasNire");
        ecdSettingsSave.Parameter<string>("Nire");
        ecdSettingsSave.Parameter<DateTime?>("ConstitutiveActsDate");
        ecdSettingsSave.Parameter<bool>("LargeCompany");
        ecdSettingsSave.Parameter<string>("ReferentialPlanCode");
        ecdSettingsSave.Parameter<string>("SignerName");
        ecdSettingsSave.Parameter<string>("SignerCpf");
        ecdSettingsSave.Parameter<string>("SignerQualificationCode");
        ecdSettingsSave.Parameter<string>("SignerEmail");
        ecdSettingsSave.Parameter<string>("SignerPhone");
        ecdSettingsSave.Parameter<string>("AccountantCrcSequence");
        ecdSettingsSave.Parameter<DateTime?>("AccountantCrcValidUntil");
        ecdSettingsSave.Returns<EcdSettings>();
        // Parâmetros da ECF (lucro real) por filial + quadro societário e ajustes do LALUR/LACS (CRUD).
        modelBuilder.ComplexType<EcfSettings>();
        var ecfSettingsGet = modelBuilder.Function("EcfSettingsGet");
        ecfSettingsGet.Parameter<string>("branchCode");
        ecfSettingsGet.Returns<EcfSettings>();
        var ecfSettingsSave = modelBuilder.Action("EcfSettingsSave");
        ecfSettingsSave.Parameter<string>("BranchCode");
        ecfSettingsSave.Parameter<string>("AssessmentForm");
        ecfSettingsSave.Parameter<string>("MainCnae");
        ecfSettingsSave.Parameter<string>("LegalEntityQualification");
        ecfSettingsSave.Parameter<string>("NatureCode");
        ecfSettingsSave.Parameter<string>("PreviousEcfHash");
        ecfSettingsSave.Returns<EcfSettings>();
        // EFD-Reinf (R-2055) por raiz de CNPJ: leituras por função, escritas por action; DTOs achatados como tipos complexos.
        modelBuilder.ComplexType<ReinfSettingsDto>();
        modelBuilder.ComplexType<ReinfOverviewRowDto>();
        modelBuilder.ComplexType<ReinfIssueDto>();
        modelBuilder.ComplexType<ReinfOverviewDto>();
        modelBuilder.ComplexType<ReinfEventDto>();
        modelBuilder.ComplexType<ReinfBatchXmlDto>();
        modelBuilder.ComplexType<ReinfContributorDto>();
        modelBuilder.Function("ReinfContributors").ReturnsCollection<ReinfContributorDto>();
        var reinfSettingsGet = modelBuilder.Function("ReinfSettingsGet");
        reinfSettingsGet.Parameter<string>("taxIdRoot");
        reinfSettingsGet.Returns<ReinfSettingsDto>();
        var reinfSettingsSave = modelBuilder.Action("ReinfSettingsSave");
        reinfSettingsSave.Parameter<string>("TaxIdRoot");
        reinfSettingsSave.Parameter<string>("BranchCode");
        reinfSettingsSave.Parameter<int>("Environment");
        reinfSettingsSave.Parameter<string>("TaxClassification");
        reinfSettingsSave.Parameter<bool>("KeepsBookkeeping");
        reinfSettingsSave.Parameter<bool>("PayrollRelief");
        reinfSettingsSave.Parameter<bool>("FineExemptionAgreement");
        reinfSettingsSave.Parameter<int?>("CompanySituation");
        reinfSettingsSave.Parameter<string>("ContactName");
        reinfSettingsSave.Parameter<string>("ContactCpf");
        reinfSettingsSave.Parameter<string>("ContactPhone");
        reinfSettingsSave.Parameter<string>("ContactEmail");
        reinfSettingsSave.Parameter<string>("ValidFrom");
        reinfSettingsSave.Parameter<string>("ClosingResponsibleName");
        reinfSettingsSave.Parameter<string>("ClosingResponsibleCpf");
        reinfSettingsSave.Parameter<string>("ClosingResponsiblePhone");
        reinfSettingsSave.Parameter<string>("ClosingResponsibleEmail");
        reinfSettingsSave.Returns<ReinfSettingsDto>();
        var reinfOverview = modelBuilder.Function("ReinfOverview");
        reinfOverview.Parameter<string>("taxIdRoot");
        reinfOverview.Parameter<string>("period");
        reinfOverview.Returns<ReinfOverviewDto>();
        var reinfEvents = modelBuilder.Function("ReinfEvents");
        reinfEvents.Parameter<string>("taxIdRoot");
        reinfEvents.Parameter<string>("period");
        reinfEvents.ReturnsCollection<ReinfEventDto>();
        var reinfBatchXml = modelBuilder.Function("ReinfBatchXml");
        reinfBatchXml.Parameter<Guid>("batchKey");
        reinfBatchXml.Returns<ReinfBatchXmlDto>();
        var reinfTransmit = modelBuilder.Action("ReinfTransmit");
        reinfTransmit.Parameter<string>("TaxIdRoot");
        reinfTransmit.Parameter<string>("Period");
        reinfTransmit.ReturnsCollection<Guid>();
        var reinfClose = modelBuilder.Action("ReinfClose");
        reinfClose.Parameter<string>("TaxIdRoot");
        reinfClose.Parameter<string>("Period");
        reinfClose.Returns<Guid>();
        var reinfReopen = modelBuilder.Action("ReinfReopen");
        reinfReopen.Parameter<string>("TaxIdRoot");
        reinfReopen.Parameter<string>("Period");
        reinfReopen.Returns<Guid>();
        var reinfReleaseUnconfirmed = modelBuilder.Action("ReinfReleaseUnconfirmed");
        reinfReleaseUnconfirmed.Parameter<string>("TaxIdRoot");
        reinfReleaseUnconfirmed.Parameter<string>("Period");
        reinfReleaseUnconfirmed.Returns<int>();
        var reinfRegistrationSend = modelBuilder.Action("ReinfRegistrationSend");
        reinfRegistrationSend.Parameter<string>("TaxIdRoot");
        reinfRegistrationSend.Returns<Guid>();
        var reinfBatchQuery = modelBuilder.Action("ReinfBatchQuery");
        reinfBatchQuery.Parameter<Guid>("BatchKey");
        modelBuilder.EntitySet<EcfPartner>("EcfPartners");
        modelBuilder.EntitySet<EcfAdjustment>("EcfAdjustments");
        // Lançamentos contábeis: GET/POST (sem PATCH/DELETE) + estorno por action de topo.
        modelBuilder.EntitySet<JournalEntry>("JournalEntries");
        modelBuilder.EntitySet<JournalEntryLine>("JournalEntryLines");
        // Lançamento padrão (CT5) + catálogo fixo de códigos e fontes.
        modelBuilder.EntitySet<StandardPosting>("StandardPostings");
        modelBuilder.EntitySet<StandardPostingLine>("StandardPostingLines");
        modelBuilder.ComplexType<SiagroB1.Application.Services.Accounting.Postings.StandardPostingDefinition>();
        modelBuilder.Function("StandardPostingCatalogGet")
            .ReturnsCollection<SiagroB1.Application.Services.Accounting.Postings.StandardPostingDefinition>();
        // Contabilização off-line: execuções (GET com $expand=Items) + pedido por action de topo.
        modelBuilder.EntitySet<OfflinePostingRun>("OfflinePostingRuns");
        modelBuilder.EntitySet<OfflinePostingRunItem>("OfflinePostingRunItems");
        var offlinePostingRequest = modelBuilder.Action("OfflinePostingRequest");
        offlinePostingRequest.Parameter<DateTime>("DateFrom");
        offlinePostingRequest.Parameter<DateTime>("DateTo");
        offlinePostingRequest.Parameter<string>("BranchCode");
        offlinePostingRequest.CollectionParameter<int>("Modules");
        offlinePostingRequest.Parameter<bool>("Simulation");
        offlinePostingRequest.ReturnsFromEntitySet<OfflinePostingRun>("OfflinePostingRuns");
        // Apuração de resultado (CTBA211): prévia por função, apurar e estornar por actions de topo.
        modelBuilder.ComplexType<SiagroB1.Application.Services.Accounting.ResultBalance>();
        // Visão gerencial (CTS): GET com $expand=Lines, POST = upsert por código.
        modelBuilder.EntitySet<ManagementView>("ManagementViews");
        modelBuilder.EntitySet<ManagementViewLine>("ManagementViewLines");
        var periodsCloseWarnings = modelBuilder.Function("AccountingPeriodsCloseWarnings");
        periodsCloseWarnings.Parameter<int>("Id");
        periodsCloseWarnings.ReturnsCollection<string>();
        var resultClosingPreview = modelBuilder.Function("AccountingResultClosingPreview");
        resultClosingPreview.Parameter<DateTime>("Date");
        resultClosingPreview.Parameter<string>("BranchCode");
        resultClosingPreview.ReturnsCollection<SiagroB1.Application.Services.Accounting.ResultBalance>();
        var resultClosingRun = modelBuilder.Action("AccountingResultClosingRun");
        resultClosingRun.Parameter<DateTime>("Date");
        resultClosingRun.Parameter<string>("BranchCode");
        resultClosingRun.Parameter<string>("History");
        resultClosingRun.ReturnsCollectionFromEntitySet<JournalEntry>("JournalEntries");
        var resultClosingReverse = modelBuilder.Action("AccountingResultClosingReverse");
        resultClosingReverse.Parameter<string>("BranchCode");
        resultClosingReverse.ReturnsCollectionFromEntitySet<JournalEntry>("JournalEntries");
        var journalEntriesReverse = modelBuilder.Action("JournalEntriesReverse");
        journalEntriesReverse.Parameter<int>("DocEntry");
        journalEntriesReverse.Parameter<DateTime>("Date");
        journalEntriesReverse.ReturnsFromEntitySet<JournalEntry>("JournalEntries");
        modelBuilder.EntitySet<UsageModel>("Usages");
        modelBuilder.EntitySet<IbsCbsRate>("IbsCbsRates");
        modelBuilder.EntitySet<RuralContributionRate>("RuralContributionRates");
        modelBuilder.EntitySet<FiscalInventoryOpeningBalance>("FiscalInventoryOpeningBalances");
        modelBuilder.EntitySet<FiscalStockAdjustment>("FiscalStockAdjustments");
        modelBuilder.EntitySet<FiscalStockPeriod>("FiscalStockPeriods");
        // Fechar/reabrir o mês do estoque fiscal: actions de topo (navegação dá 404 neste projeto).
        var fiscalStockPeriodsClose = modelBuilder.Action("FiscalStockPeriodsClose");
        fiscalStockPeriodsClose.Parameter<string>("BranchCode");
        fiscalStockPeriodsClose.Parameter<int>("Year");
        fiscalStockPeriodsClose.Parameter<int>("Month");
        fiscalStockPeriodsClose.ReturnsFromEntitySet<FiscalStockPeriod>("FiscalStockPeriods");
        var fiscalStockPeriodsReopen = modelBuilder.Action("FiscalStockPeriodsReopen");
        fiscalStockPeriodsReopen.Parameter<string>("BranchCode");
        fiscalStockPeriodsReopen.Parameter<int>("Year");
        fiscalStockPeriodsReopen.Parameter<int>("Month");
        fiscalStockPeriodsReopen.Parameter<string>("Reason");
        fiscalStockPeriodsReopen.ReturnsFromEntitySet<FiscalStockPeriod>("FiscalStockPeriods");
        modelBuilder.EntitySet<Municipality>("Municipalities");
        modelBuilder.EntitySet<Country>("Countries");
        modelBuilder.EntitySet<PaymentCondition>("PaymentConditions");
        modelBuilder.EntitySet<WithholdingTaxSetting>("WithholdingTaxSettings");
        modelBuilder.EntitySet<IcmsStateSetting>("IcmsStateSettings");
        modelBuilder.EntitySet<IcmsItemStateRate>("IcmsItemStateRates");

        // Prévia das parcelas da condição de pagamento (mesmo cálculo da emissão da NF-e).
        var paymentConditionsPreview = modelBuilder.Function("PaymentConditionsPreview");
        paymentConditionsPreview.Parameter<string>("Days");
        paymentConditionsPreview.Parameter<int>("StartRule");
        paymentConditionsPreview.Parameter<string>("PaymentMeans");
        paymentConditionsPreview.Parameter<decimal>("Total");
        paymentConditionsPreview.Parameter<DateOnly>("IssueDate");
        paymentConditionsPreview.ReturnsCollection<PaymentInstallmentPreviewDto>();

        // Configuração da NF-e por filial (NF-e STANDALONE). Senha e .pfx nunca saem.
        var branchNfeSettingsGet = modelBuilder.Function("BranchNfeSettingsGet");
        branchNfeSettingsGet.Parameter<string>("BranchCode");
        branchNfeSettingsGet.Returns<BranchNfeSettingsModel>();

        var branchNfeSettingsSave = modelBuilder.Action("BranchNfeSettingsSave");
        branchNfeSettingsSave.Parameter<string>("BranchCode");
        branchNfeSettingsSave.Parameter<int>("Environment");
        branchNfeSettingsSave.Parameter<int>("DefaultSeries");
        branchNfeSettingsSave.CollectionParameter<int>("Series");
        branchNfeSettingsSave.CollectionParameter<string>("Descriptions");
        branchNfeSettingsSave.CollectionParameter<int>("NextNumbers");
        branchNfeSettingsSave.Returns<BranchNfeSettingsModel>();

        var branchNfeSettingsUploadCertificate = modelBuilder.Action("BranchNfeSettingsUploadCertificate");
        branchNfeSettingsUploadCertificate.Parameter<string>("BranchCode");
        branchNfeSettingsUploadCertificate.Parameter<string>("Pfx");
        branchNfeSettingsUploadCertificate.Parameter<string>("Password");
        branchNfeSettingsUploadCertificate.Returns<BranchNfeSettingsModel>();

        var branchNfeSettingsTestConnection = modelBuilder.Action("BranchNfeSettingsTestConnection");
        branchNfeSettingsTestConnection.Parameter<string>("BranchCode");
        branchNfeSettingsTestConnection.Returns<NfeServiceStatusDto>();

        // Manifestação do destinatário (STANDALONE): DF-e recebidos e estado da consulta por filial, somente leitura.
        // O XML sai do EDM (pesado) e vem pela function ReceivedDfesXml. Tudo é action/function de topo: navegação e
        // late property dão 404. Enums como string; Type vai como string ("Confirmation" | "Acknowledgement" |
        // "Unknown" | "NotPerformed") porque enum em parâmetro de action dá trabalho neste EDM.
        modelBuilder.EntitySet<ReceivedDfe>("ReceivedDfes");
        modelBuilder.EntityType<ReceivedDfe>().Ignore(x => x.Xml);
        modelBuilder.EntityType<ReceivedDfe>().Ignore(x => x.ManifestationProcEventXml);
        modelBuilder.EntitySet<BranchDfeSyncState>("BranchDfeSyncStates");

        var receivedDfesSync = modelBuilder.Action("ReceivedDfesSync");
        receivedDfesSync.Parameter<string>("BranchCode");
        receivedDfesSync.Returns<DfeSyncResult>();

        var branchDfeSyncStatesSetSchedule = modelBuilder.Action("BranchDfeSyncStatesSetSchedule");
        branchDfeSyncStatesSetSchedule.Parameter<string>("BranchCode");
        branchDfeSyncStatesSetSchedule.CollectionParameter<string>("Times");
        branchDfeSyncStatesSetSchedule.ReturnsFromEntitySet<BranchDfeSyncState>("BranchDfeSyncStates");

        var receivedDfesManifest = modelBuilder.Action("ReceivedDfesManifest");
        receivedDfesManifest.Parameter<int>("Id");
        receivedDfesManifest.Parameter<string>("Type");
        receivedDfesManifest.Parameter<string>("Justification");
        receivedDfesManifest.ReturnsFromEntitySet<ReceivedDfe>("ReceivedDfes");

        var receivedDfesXml = modelBuilder.Function("ReceivedDfesXml");
        receivedDfesXml.Parameter<int>("Id");
        receivedDfesXml.Returns<ReceivedDfeXmlDto>();

        // Caixa "NF-e recebidas" do SAPB1 (GAC-1226): segundo conjunto do mesmo ReceivedDfe (o Ignore dos XMLs vale para
        // os dois), o estado da cópia e o "Atualizar".
        modelBuilder.EntitySet<ReceivedDfe>("SapReceivedDfes");
        modelBuilder.Function("SapReceivedDfesSyncStatus").Returns<SapReceivedDfeSyncStatusDto>();
        modelBuilder.Action("SapReceivedDfesSyncNow").Returns<SapReceivedSyncResult>();
        var receivedDfesEntryPreview = modelBuilder.Function("ReceivedDfesEntryPreview");
        receivedDfesEntryPreview.Parameter<int>("Id");
        receivedDfesEntryPreview.Returns<ReceivedDfeEntryPreviewDto>();
        var receivedDfesAdopt = modelBuilder.Action("ReceivedDfesAdopt");
        receivedDfesAdopt.Parameter<int>("Id");
        receivedDfesAdopt.Returns<Guid>();

        // Remetente de e-mail da empresa (STANDALONE, ADMIN). A senha só entra; nunca sai.
        var emailSettingsGet = modelBuilder.Function("EmailSettingsGet");
        emailSettingsGet.Returns<EmailSettingsModel>();

        var emailSettingsSave = modelBuilder.Action("EmailSettingsSave");
        emailSettingsSave.Parameter<string>("Host");
        emailSettingsSave.Parameter<int>("Port");
        emailSettingsSave.Parameter<bool>("UseStartTls");
        emailSettingsSave.Parameter<string>("UserName");
        emailSettingsSave.Parameter<string>("Password");
        emailSettingsSave.Parameter<string>("FromAddress");
        emailSettingsSave.Parameter<string>("FromName");
        emailSettingsSave.Parameter<bool>("AutoSendEnabled");
        emailSettingsSave.Returns<EmailSettingsModel>();

        var emailSettingsSendTest = modelBuilder.Action("EmailSettingsSendTest");
        emailSettingsSendTest.Parameter<string>("To");
        emailSettingsSendTest.Returns<EmailSendResult>();

        // Cobertura fiscal (GAC-1226 §6 e §9): Real, Fiscal e Saldo por carga, contrato e documento, e as chaves que as
        // telas precisam (a configuração SAP é só do ADMIN). Leitura liberada a qualquer usuário autenticado.
        modelBuilder.ComplexType<FiscalCoverageLinkDto>();
        modelBuilder.ComplexType<FiscalCoverageDeliveryDto>();
        modelBuilder.ComplexType<FiscalCoverageSummaryDto>();
        modelBuilder.ComplexType<FiscalCoverageOptionsDto>();
        foreach (var name in new[] { "FiscalCoverageForLoad", "FiscalCoverageForContract", "FiscalCoverageForInvoice" })
        {
            var fiscalCoverageSummary = modelBuilder.Function(name);
            fiscalCoverageSummary.Parameter<Guid>("Key");
            fiscalCoverageSummary.Returns<FiscalCoverageSummaryDto>();
        }
        modelBuilder.Function("FiscalCoverageOptions").Returns<FiscalCoverageOptionsDto>();

        // Aviso antes de confirmar o cancelamento da NF (§8, RG10): leitura de quem lê o documento; vazio fora da cobertura.
        modelBuilder.ComplexType<NfeCancellationWarningDto>();
        modelBuilder.ComplexType<NfeCancellationAdjustmentLinkDto>();
        var salesInvoicesGetCancellationWarning = modelBuilder.Function("SalesInvoicesGetCancellationWarning");
        salesInvoicesGetCancellationWarning.Parameter<Guid>("Key");
        salesInvoicesGetCancellationWarning.Returns<NfeCancellationWarningDto>();
        modelBuilder.ComplexType<FiscalCoverageLineBalanceDto>();

        // Estornar e vincular à mão (§5.4): FISCAL_COVERAGE_MANAGE ou ADMIN, conferido no controller. Motivo pode vir nulo
        // (o serviço recusa com a mensagem dele); kg e R$ como double (o OData recusa decimal como string).
        var fiscalCoverageReverseLink = modelBuilder.Action("FiscalCoverageReverseLink");
        fiscalCoverageReverseLink.Parameter<Guid>("Key");
        fiscalCoverageReverseLink.Parameter<string>("Reason").Optional();

        var fiscalCoverageCreateLink = modelBuilder.Action("FiscalCoverageCreateLink");
        fiscalCoverageCreateLink.Parameter<Guid>("SalesInvoiceItemKey");
        fiscalCoverageCreateLink.Parameter<Guid>("DeliveryItemKey");
        fiscalCoverageCreateLink.Parameter<Guid>("SalesContractKey");
        fiscalCoverageCreateLink.Parameter<double>("Quantity");
        fiscalCoverageCreateLink.Parameter<double>("Amount");
        fiscalCoverageCreateLink.Returns<Guid>();

        // Conferir a chave da nota informada à mão no TaxPlus (§5.3): devolve o nome de FiscalKeyVerification.
        var fiscalCoverageVerifyKey = modelBuilder.Action("FiscalCoverageVerifyKey");
        fiscalCoverageVerifyKey.Parameter<Guid>("Key");
        fiscalCoverageVerifyKey.Returns<string>();

        // Entregas que a linha da NF (Key) pode cobrir, com Real, Fiscal e Saldo.
        var fiscalCoverageLinkable = modelBuilder.Function("FiscalCoverageLinkableDeliveries");
        fiscalCoverageLinkable.Parameter<Guid>("Key");
        fiscalCoverageLinkable.ReturnsCollection<FiscalCoverageDeliveryDto>();

        // Cobertura fiscal da compra (GAC-1226 A1): a seção do Documento de Entrada, os contratos e as entregas que a linha pode
        // cobrir e a visão do contrato. Leitura liberada; as quatro ações exigem FISCAL_COVERAGE_MANAGE ou ADMIN (conferido no
        // controller). Kg e R$ como double (o OData recusa decimal como string); o romaneio do vínculo é opcional (só de
        // contrato). Estorno: a ação FiscalCoverageReverseLink, que já trata o vínculo de compra.
        // Entrega futura (parte B): o saldo da NF mãe pelas remessas, sozinho ou dentro das duas visões.
        modelBuilder.EnumType<PurchaseFutureDeliverySituation>();
        modelBuilder.ComplexType<PurchaseFutureDeliveryLineBalance>();
        modelBuilder.ComplexType<PurchaseFutureDeliveryRemittance>();
        modelBuilder.ComplexType<PurchaseFutureDeliveryBalance>();
        modelBuilder.ComplexType<PurchaseCoverageLinkDto>();
        modelBuilder.ComplexType<PurchaseCoveragePlanDto>();
        modelBuilder.ComplexType<PurchaseCoverageLineDto>();
        modelBuilder.ComplexType<PurchaseCoverageInvoiceDto>();
        modelBuilder.ComplexType<PurchaseCoverageContractOptionDto>();
        modelBuilder.ComplexType<PurchaseCoverageDeliveryDto>();
        modelBuilder.ComplexType<PurchaseCoverageContractDto>();

        var purchaseCoverageForInvoice = modelBuilder.Function("PurchaseCoverageForInvoice");
        purchaseCoverageForInvoice.Parameter<Guid>("Key");
        purchaseCoverageForInvoice.Returns<PurchaseCoverageInvoiceDto>();

        var purchaseCoverageLinkableContracts = modelBuilder.Function("PurchaseCoverageLinkableContracts");
        purchaseCoverageLinkableContracts.Parameter<Guid>("Key");
        purchaseCoverageLinkableContracts.ReturnsCollection<PurchaseCoverageContractOptionDto>();

        var purchaseCoverageLinkableDeliveries = modelBuilder.Function("PurchaseCoverageLinkableDeliveries");
        purchaseCoverageLinkableDeliveries.Parameter<Guid>("Key");
        purchaseCoverageLinkableDeliveries.Parameter<Guid>("PurchaseContractKey");
        purchaseCoverageLinkableDeliveries.ReturnsCollection<PurchaseCoverageDeliveryDto>();

        var purchaseCoverageForContract = modelBuilder.Function("PurchaseCoverageForContract");
        purchaseCoverageForContract.Parameter<Guid>("Key");
        purchaseCoverageForContract.Returns<PurchaseCoverageContractDto>();

        // Nulo (204) com a cobertura de compra desligada.
        var purchaseFutureDeliveryBalance = modelBuilder.Function("PurchaseInvoicesFutureDeliveryBalance");
        purchaseFutureDeliveryBalance.Parameter<Guid>("Key");
        purchaseFutureDeliveryBalance.Returns<PurchaseFutureDeliveryBalance>();

        // Ações do fiscal na entrega futura, ligadas ao Documento de Entrada: a chave vem na URL. Os parâmetros são opcionais no
        // EDM para a falta deles chegar ao serviço, que responde com a recusa de negócio.
        var purchaseInvoiceType = modelBuilder.EntityType<PurchaseInvoice>();
        // Namespace "Default" explícito: o do modelo é "SIAGROB1" (Program.cs), e a rota e a tela chamam "Default.X".
        ActionConfiguration FutureDeliveryAction(string name)
        {
            var action = purchaseInvoiceType.Action(name);
            action.Namespace = "Default";
            return action;
        }

        FutureDeliveryAction("PurchaseInvoicesMarkAsFutureDeliveryMother");
        FutureDeliveryAction("PurchaseInvoicesCloseFutureDeliveryRemittances").Parameter<string>("Reason").Optional();
        FutureDeliveryAction("PurchaseInvoicesReopenFutureDeliveryRemittances");
        FutureDeliveryAction("PurchaseInvoicesSetFutureDeliveryMother").Parameter<Guid?>("MotherKey").Optional();

        foreach (var name in new[] { "PurchaseCoverageCreateLink", "PurchaseCoveragePlanSave" })
        {
            var purchaseCoverageLink = modelBuilder.Action(name);
            purchaseCoverageLink.Parameter<Guid>("PurchaseInvoiceItemKey");
            purchaseCoverageLink.Parameter<Guid>("PurchaseContractKey");
            purchaseCoverageLink.Parameter<Guid?>("StorageTransactionKey").Optional();
            purchaseCoverageLink.Parameter<double>("Quantity");
            purchaseCoverageLink.Parameter<double>("Amount");
            purchaseCoverageLink.Returns<Guid>();
        }

        var purchaseCoverageDistribute = modelBuilder.Action("PurchaseCoverageDistribute");
        purchaseCoverageDistribute.Parameter<Guid>("Key");
        purchaseCoverageDistribute.CollectionParameter<Guid>("StorageTransactionKeys");
        purchaseCoverageDistribute.CollectionParameter<double>("Quantities");

        var purchaseCoveragePlanRemove = modelBuilder.Action("PurchaseCoveragePlanRemove");
        purchaseCoveragePlanRemove.Parameter<Guid>("Key");

        // Ajustes fiscais de venda (GAC-1226 §9): criar, ratear, lista e busca de entregas. Permissão conferida no controller;
        // kg e R$ como double (o OData recusa decimal como string) e rateio em coleções paralelas. O ODataParameterReader
        // recusa o payload que não traga todo parâmetro não opcional: o que o controller tolera ausente é Optional.
        modelBuilder.ComplexType<FiscalAdjustmentRowDto>();
        var fiscalAdjustmentsCreate = modelBuilder.Action("FiscalAdjustmentsCreate");
        fiscalAdjustmentsCreate.Parameter<string>("Type");
        fiscalAdjustmentsCreate.Parameter<Guid>("OriginInvoiceKey");
        fiscalAdjustmentsCreate.Parameter<Guid?>("OriginItemKey").Optional();
        fiscalAdjustmentsCreate.Parameter<int?>("UsageCode").Optional();
        fiscalAdjustmentsCreate.Parameter<double>("Quantity").Optional();
        fiscalAdjustmentsCreate.Parameter<double>("Amount").Optional();
        fiscalAdjustmentsCreate.Parameter<int?>("PaymentConditionCode").Optional();
        fiscalAdjustmentsCreate.Parameter<string>("TaxPayerComments").Optional();
        fiscalAdjustmentsCreate.Parameter<Guid?>("ShipmentLoadKey").Optional();
        fiscalAdjustmentsCreate.CollectionParameter<Guid>("DeliveryItemKeys").Optional();
        fiscalAdjustmentsCreate.CollectionParameter<Guid>("SalesContractKeys").Optional();
        fiscalAdjustmentsCreate.CollectionParameter<double>("Quantities").Optional();
        fiscalAdjustmentsCreate.CollectionParameter<double>("Amounts").Optional();
        fiscalAdjustmentsCreate.Returns<Guid>();

        var fiscalAdjustmentsAllocate = modelBuilder.Action("FiscalAdjustmentsAllocate");
        fiscalAdjustmentsAllocate.Parameter<Guid>("Key");
        fiscalAdjustmentsAllocate.CollectionParameter<Guid>("DeliveryItemKeys");
        fiscalAdjustmentsAllocate.CollectionParameter<Guid>("SalesContractKeys");
        fiscalAdjustmentsAllocate.CollectionParameter<double>("Quantities");
        fiscalAdjustmentsAllocate.CollectionParameter<double>("Amounts");

        var fiscalAdjustmentsList = modelBuilder.Action("FiscalAdjustmentsList");
        fiscalAdjustmentsList.Parameter<string>("CardCode").Optional();
        fiscalAdjustmentsList.Parameter<Guid?>("SalesContractKey").Optional();
        fiscalAdjustmentsList.Parameter<string>("CustomerContractNumber").Optional();
        fiscalAdjustmentsList.Parameter<string>("Status").Optional();
        fiscalAdjustmentsList.Parameter<bool>("OnlyUnallocated").Optional();
        fiscalAdjustmentsList.Parameter<string>("DateFrom").Optional();
        fiscalAdjustmentsList.Parameter<string>("DateTo").Optional(); // "yyyy-MM-dd", como as outras listas por período
        fiscalAdjustmentsList.ReturnsCollection<FiscalAdjustmentRowDto>();

        var fiscalAdjustmentsSearch = modelBuilder.Action("FiscalAdjustmentsSearchDeliveries");
        fiscalAdjustmentsSearch.Parameter<Guid?>("Key").Optional();
        fiscalAdjustmentsSearch.Parameter<Guid?>("OriginItemKey").Optional();
        fiscalAdjustmentsSearch.Parameter<Guid?>("SalesContractKey").Optional();
        fiscalAdjustmentsSearch.Parameter<string>("CustomerContractNumber").Optional();
        fiscalAdjustmentsSearch.Parameter<string>("InvoiceNumber").Optional();
        fiscalAdjustmentsSearch.Parameter<string>("TaxDocumentNumber").Optional();
        fiscalAdjustmentsSearch.Parameter<string>("LoadCode").Optional();
        fiscalAdjustmentsSearch.Parameter<string>("CardCode").Optional(); // devolução do cliente / ajuste contábil: sem Key nem linha
        fiscalAdjustmentsSearch.Parameter<string>("ItemCode").Optional();
        fiscalAdjustmentsSearch.Parameter<bool>("OnlyFinalWithBalance").Optional();
        fiscalAdjustmentsSearch.ReturnsCollection<FiscalCoverageDeliveryDto>();

        // Parte B (GAC-1226): devolução emitida pelo cliente e ajuste contábil. Tudo Optional: o controller entrega o que falta ao
        // serviço, que responde com a mensagem dele (400), em vez de o leitor de parâmetros recusar antes. Kg e R$ com sinal.
        var fiscalAdjustmentsRegisterCustomerReturn = modelBuilder.Action("FiscalAdjustmentsRegisterCustomerReturn");
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("CardCode").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("BranchCode").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("AccessKey").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("Number").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("Series").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("IssueDate").Optional(); // "yyyy-MM-dd"
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<Guid?>("OriginInvoiceKey").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<Guid?>("OriginItemKey").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("ItemCode").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<int?>("UsageCode").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<double>("Quantity").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<double>("Amount").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Parameter<string>("TaxPayerComments").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.CollectionParameter<Guid>("DeliveryItemKeys").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.CollectionParameter<Guid>("SalesContractKeys").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.CollectionParameter<double>("Quantities").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.CollectionParameter<double>("Amounts").Optional();
        fiscalAdjustmentsRegisterCustomerReturn.Returns<Guid>();

        var fiscalAccountingAdjustmentsCreate = modelBuilder.Action("FiscalAccountingAdjustmentsCreate");
        fiscalAccountingAdjustmentsCreate.Parameter<Guid?>("DeliveryItemKey").Optional();
        fiscalAccountingAdjustmentsCreate.Parameter<Guid?>("SalesContractKey").Optional();
        fiscalAccountingAdjustmentsCreate.Parameter<double>("Quantity").Optional();
        fiscalAccountingAdjustmentsCreate.Parameter<double>("Amount").Optional();
        fiscalAccountingAdjustmentsCreate.Parameter<string>("Reason").Optional();
        fiscalAccountingAdjustmentsCreate.Parameter<string>("AccountingReference").Optional();
        fiscalAccountingAdjustmentsCreate.Returns<Guid>();

        // Integração SAP (SAPB1, ADMIN): sincronização do cancelamento das invoices vinculadas (GAC-1226).
        // InvoiceSyncLastRunAt é só leitura: o servidor ignora o que vier do cliente.
        var sapIntegrationSettingsGet = modelBuilder.Function("SapIntegrationSettingsGet");
        sapIntegrationSettingsGet.Returns<SapIntegrationSettingsModel>();

        var sapIntegrationSettingsSave = modelBuilder.Action("SapIntegrationSettingsSave");
        sapIntegrationSettingsSave.Parameter<bool>("InvoiceSyncEnabled");
        sapIntegrationSettingsSave.Parameter<int>("InvoiceSyncIntervalMinutes");
        sapIntegrationSettingsSave.Parameter<string>("RuralProducerGroupCodes").Optional();
        // Cobertura fiscal (GAC-1226): opcionais; nulo mantém o gravado. Decimais como double (o OData recusa string).
        sapIntegrationSettingsSave.Parameter<bool?>("FiscalCoverageEnabled").Optional();
        sapIntegrationSettingsSave.Parameter<DateTimeOffset?>("FiscalCoverageStartDate").Optional();
        sapIntegrationSettingsSave.Parameter<bool?>("PurchaseCoverageEnabled").Optional();
        sapIntegrationSettingsSave.Parameter<DateTimeOffset?>("PurchaseCoverageStartDate").Optional();
        sapIntegrationSettingsSave.Parameter<bool?>("AdvanceBillingEnabled").Optional();
        sapIntegrationSettingsSave.Parameter<bool?>("FiscalAdjustmentsEnabled").Optional();
        sapIntegrationSettingsSave.Parameter<bool?>("CoverageRequireSameItem").Optional();
        sapIntegrationSettingsSave.Parameter<double?>("CoverageToleranceQuantity").Optional();
        sapIntegrationSettingsSave.Parameter<double?>("CoverageToleranceAmount").Optional();
        sapIntegrationSettingsSave.Parameter<int?>("NfeCancellationDeadlineHours").Optional();
        sapIntegrationSettingsSave.Parameter<string>("NfeCancellationWarningText").Optional();
        // Utilizações padrão da entrega futura na compra: nulo mandado limpa; ausente mantém.
        sapIntegrationSettingsSave.Parameter<int?>("FutureDeliveryMotherUsageCode").Optional();
        sapIntegrationSettingsSave.Parameter<int?>("FutureDeliveryRemittanceUsageCode").Optional();
        sapIntegrationSettingsSave.Returns<SapIntegrationSettingsModel>();

        // "Sincronizar agora": roda a sincronização da empresa corrente sem esperar o intervalo e devolve a
        // configuração atualizada (a tela mostra a nova "última execução").
        var sapInvoiceSyncRunNow = modelBuilder.Action("SapInvoiceSyncRunNow");
        sapInvoiceSyncRunNow.Returns<SapIntegrationSettingsModel>();

        // E-mail da NF-e (STANDALONE): reenvio manual, destinatários padrão do diálogo e histórico (somente leitura).
        foreach (var prefix in new[] { "SalesInvoices", "PurchaseInvoices" })
        {
            var sendNfeEmail = modelBuilder.Action($"{prefix}SendNfeEmail");
            sendNfeEmail.Parameter<Guid>("Key");
            sendNfeEmail.CollectionParameter<string>("Recipients");
        }

        var transportDocumentsSendEmail = modelBuilder.Action("TransportDocumentsSendEmail");
        transportDocumentsSendEmail.Parameter<Guid>("Key");
        transportDocumentsSendEmail.CollectionParameter<string>("Recipients");

        // DocumentType: 1 = Sales, 2 = Purchase, 3 = Transport (CT-e).
        var nfeEmailDefaultRecipients = modelBuilder.Function("NfeEmailDefaultRecipients");
        nfeEmailDefaultRecipients.Parameter<int>("DocumentType");
        nfeEmailDefaultRecipients.Parameter<Guid>("Key");
        nfeEmailDefaultRecipients.ReturnsCollection<string>();

        modelBuilder.EntitySet<NfeEmailMessage>("NfeEmailMessages");

        var companiesTestConnection = modelBuilder.Action("CompaniesTestConnection");
        companiesTestConnection.Parameter<string>("Code");
        companiesTestConnection.Parameter<string>("ConnectionString");
        companiesTestConnection.Returns<CompanyTestConnectionResult>();

        var salesInvoicesIssueNfe = modelBuilder.Action("SalesInvoicesIssueNfe");
        salesInvoicesIssueNfe.Parameter<Guid>("Key");
        // Opcional desde GAC-1226 parte B: em SAPB1 a série vem da sequência do SAP; o controller a exige em STANDALONE.
        salesInvoicesIssueNfe.Parameter<int>("Series").Optional();
        salesInvoicesIssueNfe.Returns<NfeIssueOutcomeDto>();

        // "Atualizar situação" (GAC-1226 parte B, SAPB1): a sincronização com o SAP só deste documento; mesmo desfecho
        // do "Transmitir NF-e".
        var salesInvoicesRefreshSapStatus = modelBuilder.Action("SalesInvoicesRefreshSapStatus");
        salesInvoicesRefreshSapStatus.Parameter<Guid>("Key");
        salesInvoicesRefreshSapStatus.Returns<NfeIssueOutcomeDto>();

        // "Atualizar situação" do Documento de Entrada lançado no SAP (GAC-1226 fatia 3, SAPB1).
        var purchaseInvoicesRefreshSapStatus = modelBuilder.Action("PurchaseInvoicesRefreshSapStatus");
        purchaseInvoicesRefreshSapStatus.Parameter<Guid>("Key");
        purchaseInvoicesRefreshSapStatus.Returns<SiagroB1.Domain.Dtos.Sap.PurchaseInvoiceSapStatusDto>();

        var salesInvoicesConsultNfe = modelBuilder.Action("SalesInvoicesConsultNfe");
        salesInvoicesConsultNfe.Parameter<Guid>("Key");
        salesInvoicesConsultNfe.Returns<NfeIssueOutcomeDto>();

        var salesInvoicesCompleteNfeConfirmation = modelBuilder.Action("SalesInvoicesCompleteNfeConfirmation");
        salesInvoicesCompleteNfeConfirmation.Parameter<Guid>("Key");
        salesInvoicesCompleteNfeConfirmation.Returns<NfeIssueOutcomeDto>();

        // NF-e de entrada própria (spec 2026-10-05).
        var purchaseInvoicesIssueNfe = modelBuilder.Action("PurchaseInvoicesIssueNfe");
        purchaseInvoicesIssueNfe.Parameter<Guid>("Key");
        // Opcional desde GAC-1226 fatia 4: na contra-nota do SAP a série vem da sequência do SAP; o controller a exige em STANDALONE.
        purchaseInvoicesIssueNfe.Parameter<int>("Series").Optional();
        purchaseInvoicesIssueNfe.Returns<NfeIssueOutcomeDto>();

        var purchaseInvoicesConsultNfe = modelBuilder.Action("PurchaseInvoicesConsultNfe");
        purchaseInvoicesConsultNfe.Parameter<Guid>("Key");
        purchaseInvoicesConsultNfe.Returns<NfeIssueOutcomeDto>();

        var purchaseInvoicesCompleteNfeConfirmation = modelBuilder.Action("PurchaseInvoicesCompleteNfeConfirmation");
        purchaseInvoicesCompleteNfeConfirmation.Parameter<Guid>("Key");
        purchaseInvoicesCompleteNfeConfirmation.Returns<NfeIssueOutcomeDto>();

        // Cancelamento da NF-e (spec 2026-10-05): evento 110111 com justificativa + conclusão da fase local.
        foreach (var prefix in new[] { "SalesInvoices", "PurchaseInvoices" })
        {
            var cancelNfe = modelBuilder.Action($"{prefix}CancelNfe");
            cancelNfe.Parameter<Guid>("Key");
            cancelNfe.Parameter<string>("Justification");
            cancelNfe.Returns<NfeIssueOutcomeDto>();

            var completeCancellation = modelBuilder.Action($"{prefix}CompleteNfeCancellation");
            completeCancellation.Parameter<Guid>("Key");
            completeCancellation.Returns<NfeIssueOutcomeDto>();

            // Inutilização da numeração (spec 2026-10-08): NF-e rejeitada de documento cancelado.
            var voidNumber = modelBuilder.Action($"{prefix}VoidNfeNumber");
            voidNumber.Parameter<Guid>("Key");
            voidNumber.Parameter<string>("Justification");
            voidNumber.Returns<NfeIssueOutcomeDto>();

            // CC-e (spec 2026-10-06): evento 110110 com o texto da correção.
            var sendCorrection = modelBuilder.Action($"{prefix}SendNfeCorrection");
            sendCorrection.Parameter<Guid>("Key");
            sendCorrection.Parameter<string>("Text");
            sendCorrection.Returns<NfeCorrectionOutcomeDto>();
        }

        // NF-e de devolução (spec 2026-10-04): cria a devolução própria a partir da venda autorizada.
        // ⚠️ Quantities em double, paralelo a OriginItemKeys, como no SalesInvoicesReturn: o UI5
        // serializa Edm.Decimal como string e o 400 não nomeia o campo.
        var salesInvoicesCreateNfeReturn = modelBuilder.Action("SalesInvoicesCreateNfeReturn");
        salesInvoicesCreateNfeReturn.Parameter<Guid>("Key");
        salesInvoicesCreateNfeReturn.CollectionParameter<Guid>("OriginItemKeys");
        salesInvoicesCreateNfeReturn.CollectionParameter<double>("Quantities");
        salesInvoicesCreateNfeReturn.Parameter<string>("Reason");
        salesInvoicesCreateNfeReturn.Returns<Guid>();

        // Informar/remover a nota que o cliente emitiu para a devolução (GAC-1226 §6.4).
        var salesReturnsInformTaxDocument = modelBuilder.Action("SalesReturnsInformTaxDocument");
        salesReturnsInformTaxDocument.Parameter<Guid>("Key");
        salesReturnsInformTaxDocument.Parameter<string>("Number");
        salesReturnsInformTaxDocument.Parameter<string>("Series");
        salesReturnsInformTaxDocument.Parameter<string>("AccessKey");
        salesReturnsInformTaxDocument.Parameter<DateTime>("IssueDate");
        salesReturnsInformTaxDocument.Returns<NfeIssueOutcomeDto>();

        var salesReturnsRemoveTaxDocument = modelBuilder.Action("SalesReturnsRemoveTaxDocument");
        salesReturnsRemoveTaxDocument.Parameter<Guid>("Key");
        salesReturnsRemoveTaxDocument.Returns<NfeIssueOutcomeDto>();

        // Complemento de ICMS (spec 2026-10-18 S2): cria o complemento Pendente a partir da venda autorizada.
        // IcmsBases/IcmsValues em double, paralelos a OriginItemKeys, pelo mesmo motivo das Quantities acima.
        var salesInvoicesCreateIcmsComplement = modelBuilder.Action("SalesInvoicesCreateIcmsComplement");
        salesInvoicesCreateIcmsComplement.Parameter<Guid>("Key");
        salesInvoicesCreateIcmsComplement.CollectionParameter<Guid>("OriginItemKeys");
        salesInvoicesCreateIcmsComplement.CollectionParameter<double>("IcmsBases");
        salesInvoicesCreateIcmsComplement.CollectionParameter<double>("IcmsValues");
        salesInvoicesCreateIcmsComplement.Returns<Guid>();

        var salesInvoicesNfeReturnableItems = modelBuilder.Function("SalesInvoicesNfeReturnableItems");
        salesInvoicesNfeReturnableItems.Parameter<Guid>("Key");
        salesInvoicesNfeReturnableItems.ReturnsCollection<SalesInvoiceNfeReturnableItemDto>();

        // Devolução de compra (spec 2026-10-05): cria a devolução a partir da entrada própria autorizada.
        var purchaseInvoicesCreateNfeReturn = modelBuilder.Action("PurchaseInvoicesCreateNfeReturn");
        purchaseInvoicesCreateNfeReturn.Parameter<Guid>("Key");
        purchaseInvoicesCreateNfeReturn.CollectionParameter<Guid>("OriginItemKeys");
        purchaseInvoicesCreateNfeReturn.CollectionParameter<double>("Quantities");
        // nItem digitado da entrada de terceiro, paralelo a OriginItemKeys (0 = não informado). Opcional: em SAPB1 a tela
        // não manda (GAC-1226 fatia 5) — parâmetro obrigatório ausente faz o ODataActionParameters chegar nulo.
        purchaseInvoicesCreateNfeReturn.CollectionParameter<int>("ItemNumbers").Optional();
        purchaseInvoicesCreateNfeReturn.Parameter<string>("Reason");
        purchaseInvoicesCreateNfeReturn.Returns<Guid>();

        // Contra-nota a partir da escrituração da NF-e do produtor (spec 2026-10-10 §5).
        var purchaseInvoicesCreateCounterNote = modelBuilder.Action("PurchaseInvoicesCreateCounterNote");
        purchaseInvoicesCreateCounterNote.Parameter<Guid>("Key");
        purchaseInvoicesCreateCounterNote.Returns<Guid>();

        // Entrada do produtor rural em SAPB1 (GAC-1226 A2): confirma só no Siagro e gera a contra-nota na mesma ação.
        var purchaseInvoicesConfirmWithCounterNote = modelBuilder.Action("PurchaseInvoicesConfirmWithCounterNote");
        purchaseInvoicesConfirmWithCounterNote.Parameter<Guid>("Key");
        purchaseInvoicesConfirmWithCounterNote.Returns<ProducerEntryResultDto>();

        // Vínculo do CT-e com as NF-e transportadas (spec 2026-10-17). AccessKey anulável: o serviço recusa com mensagem.
        var purchaseInvoicesTransportedDocumentAdd = modelBuilder.Action("PurchaseInvoicesTransportedDocumentAdd");
        purchaseInvoicesTransportedDocumentAdd.Parameter<Guid>("Key");
        purchaseInvoicesTransportedDocumentAdd.Parameter<string>("AccessKey").Nullable = true;
        purchaseInvoicesTransportedDocumentAdd.Returns<Guid>();

        var purchaseInvoicesTransportedDocumentRemove = modelBuilder.Action("PurchaseInvoicesTransportedDocumentRemove");
        purchaseInvoicesTransportedDocumentRemove.Parameter<Guid>("Key");

        var purchaseInvoicesTransportedDocumentsRelink = modelBuilder.Action("PurchaseInvoicesTransportedDocumentsRelink");
        purchaseInvoicesTransportedDocumentsRelink.Parameter<Guid>("Key");

        // Remessa para depósito em armazém de terceiro (spec 2026-10-10). UnitPrice é double: Edm.Decimal chega como
        // string e o OData recusa.
        var shipmentReleasesCreateStorageRemittance = modelBuilder.Action("ShipmentReleasesCreateStorageRemittance");
        shipmentReleasesCreateStorageRemittance.Parameter<Guid>("ShipmentReleaseKey");
        shipmentReleasesCreateStorageRemittance.Parameter<int>("UsageCode");
        shipmentReleasesCreateStorageRemittance.Parameter<double>("UnitPrice");
        shipmentReleasesCreateStorageRemittance.Returns<Guid>();

        // Reconciliação do retorno de depósito com os romaneios (spec 2026-10-10 §3.5).
        var purchaseInvoicesReconcileStorageReturn = modelBuilder.Action("PurchaseInvoicesReconcileStorageReturn");
        purchaseInvoicesReconcileStorageReturn.Parameter<Guid>("Key");
        purchaseInvoicesReconcileStorageReturn.CollectionParameter<Guid>("TransactionKeys");

        var purchaseInvoicesUndoStorageReturnReconciliation = modelBuilder.Action("PurchaseInvoicesUndoStorageReturnReconciliation");
        purchaseInvoicesUndoStorageReturnReconciliation.Parameter<Guid>("Key");
        purchaseInvoicesUndoStorageReturnReconciliation.Parameter<Guid>("TransactionKey");

        var purchaseInvoicesStorageReturnTransactions = modelBuilder.Function("PurchaseInvoicesStorageReturnTransactions");
        purchaseInvoicesStorageReturnTransactions.Parameter<Guid>("Key");
        purchaseInvoicesStorageReturnTransactions.ReturnsCollection<StorageReturnTransactionDto>();

        var shipmentReleasesStorageRemittanceSummary = modelBuilder.Function("ShipmentReleasesStorageRemittanceSummary");
        shipmentReleasesStorageRemittanceSummary.Parameter<Guid>("Key");
        shipmentReleasesStorageRemittanceSummary.Returns<StorageRemittanceSummaryDto>();

        // Notas de custódia em armazém próprio (spec 2026-10-12). Role vai como string (nome do enum) e UnitPrice como
        // double: enum e Edm.Decimal em parâmetro de action dão trabalho no OData.
        var storageTransactionsCreateCustodyDocument = modelBuilder.Action("StorageTransactionsCreateCustodyDocument");
        storageTransactionsCreateCustodyDocument.Parameter<Guid>("StorageTransactionKey");
        storageTransactionsCreateCustodyDocument.Parameter<string>("Role");
        storageTransactionsCreateCustodyDocument.Parameter<int>("UsageCode");
        storageTransactionsCreateCustodyDocument.Parameter<double>("UnitPrice");
        storageTransactionsCreateCustodyDocument.Returns<Guid>();

        var storageTransactionsCustodySummary = modelBuilder.Function("StorageTransactionsCustodySummary");
        storageTransactionsCustodySummary.Parameter<Guid>("Key");
        storageTransactionsCustodySummary.Returns<StorageCustodySummaryDto>();

        var purchaseInvoicesNfeReturnableItems = modelBuilder.Function("PurchaseInvoicesNfeReturnableItems");
        purchaseInvoicesNfeReturnableItems.Parameter<Guid>("Key");
        purchaseInvoicesNfeReturnableItems.ReturnsCollection<PurchaseInvoiceNfeReturnableItemDto>();

        // Complemento de valor de emissão própria (spec 2026-10-14): itens das entradas próprias autorizadas do
        // fornecedor e da filial do cabeçalho. Rota por atributo: as strings chegam com as aspas (o controller tira).
        var purchaseInvoicesComplementCandidates = modelBuilder.Function("PurchaseInvoicesGetComplementCandidates");
        purchaseInvoicesComplementCandidates.Parameter<string>("CardCode");
        purchaseInvoicesComplementCandidates.Parameter<string>("BranchCode");
        purchaseInvoicesComplementCandidates.ReturnsCollection<PurchaseInvoiceComplementCandidateDto>();

        // notifications
        modelBuilder.EntitySet<NotificationGroup>("NotificationGroups");
        modelBuilder.EntitySet<NotificationGroupMember>("NotificationGroupMembers");
        modelBuilder.EntitySet<NotificationGroupSubscription>("NotificationGroupSubscriptions");
        modelBuilder.EntitySet<NotificationOutboxMessage>("NotificationOutboxMessages");
        modelBuilder.EntitySet<NotificationDeliveryLog>("NotificationDeliveryLogs");
        modelBuilder.EntitySet<PurchaseContract>("PurchaseContracts");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseContract))
            .AddProperty(typeof(PurchaseContract).GetProperty(nameof(PurchaseContract.TotalStandard)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseContract))
            .AddProperty(typeof(PurchaseContract).GetProperty(nameof(PurchaseContract.TotalAvailableToRelease)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseContract))
            .AddProperty(typeof(PurchaseContract).GetProperty(nameof(PurchaseContract.AvaiableVolume)));
        modelBuilder.EntitySet<SalesContract>("SalesContracts");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesContract))
            .AddProperty(typeof(SalesContract).GetProperty(nameof(SalesContract.TotalPrice)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesContract))
            .AddProperty(typeof(SalesContract).GetProperty(nameof(SalesContract.AvaiableVolume)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesContract))
            .AddProperty(typeof(SalesContract).GetProperty(nameof(SalesContract.TotalShipmentReleases)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesContract))
            .AddProperty(typeof(SalesContract).GetProperty(nameof(SalesContract.TotalAvailableToRelease)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesContract))
            .AddProperty(typeof(SalesContract).GetProperty(nameof(SalesContract.PhysicalAvailableToRelease)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesContract))
            .AddProperty(typeof(SalesContract).GetProperty(nameof(SalesContract.AvailableVolumeToPricing)));

        modelBuilder.EntitySet<SalesContractPriceFixation>("SalesContractsPriceFixations");

        modelBuilder.EntitySet<SalesContractDeliveryLocation>("SalesContractsDeliveryLocations");

        modelBuilder.EntitySet<SalesContractChangeLog>("SalesContractsChangeLogs");

        modelBuilder.EntitySet<SalesContractComment>("SalesContractsComments");

        modelBuilder.EntitySet<SalesContractAttachment>("SalesContractsAttachments");

        // Minutas — fase 1 (spec 2026-09-21)
        modelBuilder.EntitySet<ContractTemplate>("ContractTemplates");
        modelBuilder.EntitySet<CompanySignatory>("CompanySignatories");
        modelBuilder.EntitySet<BusinessPartnerSignatory>("BusinessPartnerSignatories");

        var contractTemplatesListPlaceholders = modelBuilder.Function("ContractTemplatesListPlaceholders");
        contractTemplatesListPlaceholders.Parameter<string>("ContractType");
        contractTemplatesListPlaceholders.ReturnsCollection<ContractDraftPlaceholderDto>();

        modelBuilder.EntitySet<ContractDraft>("ContractDrafts");
        modelBuilder.EntitySet<ContractDraftSigner>("ContractDraftSigners");

        var contractDraftsCreate = modelBuilder.Action("ContractDraftsCreate");
        contractDraftsCreate.Parameter<string>("ContractType");
        contractDraftsCreate.Parameter<Guid>("ContractKey");
        contractDraftsCreate.Parameter<Guid>("TemplateKey");
        contractDraftsCreate.Parameter<string>("DraftType").Optional();
        contractDraftsCreate.Parameter<string>("Description").Optional();
        contractDraftsCreate.Returns<IActionResult>();

        var contractDraftsUpdate = modelBuilder.Action("ContractDraftsUpdate");
        contractDraftsUpdate.Parameter<Guid>("Key");
        contractDraftsUpdate.Parameter<string>("Description").Optional();
        contractDraftsUpdate.Parameter<string>("DraftType").Optional();
        contractDraftsUpdate.Parameter<string>("BodyHtml");
        contractDraftsUpdate.Returns<IActionResult>();

        var contractDraftsDelete = modelBuilder.Action("ContractDraftsDelete");
        contractDraftsDelete.Parameter<Guid>("Key");
        contractDraftsDelete.Returns<IActionResult>();

        var contractDraftsListByContract = modelBuilder.Function("ContractDraftsListByContract");
        contractDraftsListByContract.Parameter<string>("ContractType");
        contractDraftsListByContract.Parameter<Guid>("ContractKey");
        contractDraftsListByContract.ReturnsCollection<ContractDraftDto>();

        var contractDraftsGetBody = modelBuilder.Function("ContractDraftsGetBody");
        contractDraftsGetBody.Parameter<Guid>("Key");
        contractDraftsGetBody.Returns<string>();

        var contractDraftsDownloadPdf = modelBuilder.Function("ContractDraftsDownloadPdf");
        contractDraftsDownloadPdf.Parameter<Guid>("Key");
        contractDraftsDownloadPdf.Returns<IActionResult>();

        var contractDraftsSendToSignature = modelBuilder.Action("ContractDraftsSendToSignature");
        contractDraftsSendToSignature.Parameter<Guid>("Key");
        contractDraftsSendToSignature.Returns<IActionResult>();

        var contractDraftsCancel = modelBuilder.Action("ContractDraftsCancel");
        contractDraftsCancel.Parameter<Guid>("Key");
        contractDraftsCancel.Returns<IActionResult>();

        var contractDraftsRefreshState = modelBuilder.Function("ContractDraftsRefreshState");
        contractDraftsRefreshState.Parameter<Guid>("Key");
        contractDraftsRefreshState.Returns<bool>();

        modelBuilder.EntitySet<ShipmentRelease>("ShipmentReleases");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(ShipmentRelease))
            .AddProperty(typeof(ShipmentRelease).GetProperty(nameof(ShipmentRelease.AvailableQuantity)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(ShipmentRelease))
            .AddProperty(typeof(ShipmentRelease).GetProperty(nameof(ShipmentRelease.ConsumedQuantity)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(ShipmentRelease))
            .AddProperty(typeof(ShipmentRelease).GetProperty(nameof(ShipmentRelease.ReturnedToContractQuantity)));
        modelBuilder.EntitySet<SalesShipmentRelease>("SalesShipmentReleases");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesShipmentRelease))
            .AddProperty(typeof(SalesShipmentRelease).GetProperty(nameof(SalesShipmentRelease.AvailableQuantity)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesShipmentRelease))
            .AddProperty(typeof(SalesShipmentRelease).GetProperty(nameof(SalesShipmentRelease.ConsumedQuantity)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesShipmentRelease))
            .AddProperty(typeof(SalesShipmentRelease).GetProperty(nameof(SalesShipmentRelease.ReturnedToContractQuantity)));
        modelBuilder.EntitySet<SalesInvoice>("SalesInvoices");
        modelBuilder.EntitySet<SalesInvoiceListRow>("SalesInvoiceListRows");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalInvoiceItems)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalInvoiceTaxes)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalInvoiceIbsCbs)));
        // Frete, seguro, desconto e outras despesas (spec 2026-10-05 §4.2): calculadas, entram no EDM à mão como o
        // TotalInvoiceItems — sem estas linhas o $select devolve 400.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalFreight)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalInsurance)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalOtherExpenses)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.TotalDiscount)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.GrandTotal)));
        // Contrato de venda do documento, derivado das linhas (ver SalesInvoice). Sem estas
        // linhas as propriedades não entram no EDM e o $select da tela da carga devolve 400.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.SalesContractCode)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.SalesContractComplement)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
            .AddProperty(typeof(SalesInvoice).GetProperty(nameof(SalesInvoice.SalesContractFreightCostStandard)));
        // GAC-1195: descarga e conferência do documento, derivadas das linhas, no grid da carga.
        foreach (var name in new[]
                 {
                     nameof(SalesInvoice.EffectiveQuantity), nameof(SalesInvoice.TicketDeliveredQuantity),
                     nameof(SalesInvoice.DeliveredQuantity), nameof(SalesInvoice.IsDischarged),
                     nameof(SalesInvoice.IsDeliveryClosed),
                 })
            modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoice))
                .AddProperty(typeof(SalesInvoice).GetProperty(name));
        modelBuilder.EntitySet<SalesInvoiceItem>("SalesInvoicesItems");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoiceItem))
            .AddProperty(typeof(SalesInvoiceItem).GetProperty(nameof(SalesInvoiceItem.Total)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoiceItem))
            .AddProperty(typeof(SalesInvoiceItem).GetProperty(nameof(SalesInvoiceItem.TotalTaxes)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoiceItem))
            .AddProperty(typeof(SalesInvoiceItem).GetProperty(nameof(SalesInvoiceItem.TotalIbsCbs)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoiceItem))
            .AddProperty(typeof(SalesInvoiceItem).GetProperty(nameof(SalesInvoiceItem.GrandTotal)));
        // Precisa ser explícito mesmo sendo coluna mapeada: o setter é privado (quem escreve
        // é o SQL Server) e a convenção do ODataConventionModelBuilder pula propriedade sem
        // setter público — sem esta linha ela não entra no EDM e o $select devolve 400.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoiceItem))
            .AddProperty(typeof(SalesInvoiceItem).GetProperty(nameof(SalesInvoiceItem.DeliveryDifference)));
        // Quebra apurada da linha de saída: quem a consome agora é a linha do DOCUMENTO DE
        // ENTRADA tipo devolução, que a espelha para conferir o fiscal contra o físico.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(SalesInvoiceItem))
            .AddProperty(typeof(SalesInvoiceItem).GetProperty(nameof(SalesInvoiceItem.AssessedShortage)));

        modelBuilder.EntitySet<SalesInvoiceChangeLog>("SalesInvoicesChangeLogs");
        // Histórico de CC-e: somente leitura; o XML do evento sai do EDM (download pela function).
        modelBuilder.EntitySet<SalesInvoiceNfeCorrection>("SalesInvoicesNfeCorrections");
        modelBuilder.EntitySet<SalesInvoiceDivergence>("SalesInvoiceDivergences");
        modelBuilder.EntityType<SalesInvoiceNfeCorrection>().Ignore(x => x.ProcEventXml);
        modelBuilder.EntitySet<SalesInvoiceComment>("SalesInvoicesComments");

        // Documento de ENTRADA: NF de fornecedor, venda futura do produtor e suas remessas,
        // insumo, serviço, e a devolução emitida pelo cliente.
        modelBuilder.EntitySet<PurchaseInvoice>("PurchaseInvoices");
        modelBuilder.EntitySet<PurchaseInvoiceItem>("PurchaseInvoicesItems");
        modelBuilder.EntitySet<PurchaseInvoiceComment>("PurchaseInvoicesComments");
        modelBuilder.EntitySet<PurchaseInvoiceTransportedDocument>("PurchaseInvoiceTransportedDocuments");
        modelBuilder.EntitySet<PurchaseInvoiceChangeLog>("PurchaseInvoicesChangeLogs");
        modelBuilder.EntitySet<PurchaseInvoiceNfeCorrection>("PurchaseInvoicesNfeCorrections");
        modelBuilder.EntityType<PurchaseInvoiceNfeCorrection>().Ignore(x => x.ProcEventXml);

        // Calculadas: a convenção do ODataConventionModelBuilder não as inclui sozinha, e sem
        // estas linhas o $select devolve 400.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalInvoiceItems)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.Total)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.AssessedShortage)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.Difference)));

        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalInvoiceTaxes)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalInvoiceIbsCbs)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalFunrural)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.NetPayable)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalWithheld)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.FunruralValue)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.TotalTaxes)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.TotalIbsCbs)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoiceItem))
            .AddProperty(typeof(PurchaseInvoiceItem).GetProperty(nameof(PurchaseInvoiceItem.GrandTotal)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalFreight)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalInsurance)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalOtherExpenses)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.TotalDiscount)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(PurchaseInvoice))
            .AddProperty(typeof(PurchaseInvoice).GetProperty(nameof(PurchaseInvoice.GrandTotal)));

        var purchaseInvoicesImportXml = modelBuilder.Action("PurchaseInvoicesImportXml");
        purchaseInvoicesImportXml.Parameter<string>("XmlContent");
        purchaseInvoicesImportXml.Parameter<string>("FileName");
        // Tipado, e não IActionResult: é o que faz a resposta sair em PascalCase pelo EDM.
        purchaseInvoicesImportXml.Returns<PurchaseInvoiceDraftDto>();

        var purchaseInvoicesConfirm = modelBuilder.Action("PurchaseInvoicesConfirm");
        purchaseInvoicesConfirm.Parameter<Guid>("Key");
        purchaseInvoicesConfirm.Returns<IActionResult>();

        var purchaseInvoicesReverseConfirm = modelBuilder.Action("PurchaseInvoicesReverseConfirm");
        purchaseInvoicesReverseConfirm.Parameter<Guid>("Key");
        purchaseInvoicesReverseConfirm.Returns<IActionResult>();

        var purchaseInvoicesCancel = modelBuilder.Action("PurchaseInvoicesCancel");
        purchaseInvoicesCancel.Parameter<Guid>("Key");
        purchaseInvoicesCancel.Returns<IActionResult>();

        var purchaseInvoicesCommentCreate = modelBuilder.Action("PurchaseInvoicesCommentCreate");
        purchaseInvoicesCommentCreate.Parameter<Guid>("InvoiceKey");
        purchaseInvoicesCommentCreate.Parameter<string>("Text");
        purchaseInvoicesCommentCreate.Returns<IActionResult>();

        var purchaseInvoicesCommentUpdate = modelBuilder.Action("PurchaseInvoicesCommentUpdate");
        purchaseInvoicesCommentUpdate.Parameter<Guid>("Key");
        purchaseInvoicesCommentUpdate.Parameter<string>("Text");
        purchaseInvoicesCommentUpdate.Returns<IActionResult>();

        var purchaseInvoicesCommentDelete = modelBuilder.Action("PurchaseInvoicesCommentDelete");
        purchaseInvoicesCommentDelete.Parameter<Guid>("Key");
        purchaseInvoicesCommentDelete.Returns<IActionResult>();

        var purchaseInvoicesOriginItems = modelBuilder.Function("PurchaseInvoicesOriginItems");
        purchaseInvoicesOriginItems.Parameter<string>("CardCode");
        purchaseInvoicesOriginItems.ReturnsCollection<PurchaseInvoiceOriginItemDto>();
        modelBuilder.EntitySet<DocNumber>("DocNumbers");
        modelBuilder.EntitySet<WeighingTicket>("WeighingTickets");
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(WeighingTicket))
            .AddProperty(typeof(WeighingTicket).GetProperty(nameof(WeighingTicket.GrossWeight)));
        modelBuilder.EntitySet<QualityInspection>("WeighingTicketsQualityInspections");
        modelBuilder.EntitySet<ShipmentLoad>("ShipmentLoads");
        // [NotMapped] tira a propriedade do EDM tambem - sem estes dois AddProperty o
        // =AvailableQuantity devolve 400 e a tela nao consegue mostrar o saldo.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(ShipmentLoad))
            .AddProperty(typeof(ShipmentLoad).GetProperty(nameof(ShipmentLoad.AvailableQuantity)));
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(ShipmentLoad))
            .AddProperty(typeof(ShipmentLoad).GetProperty(nameof(ShipmentLoad.IsFullyInvoiced)));
        modelBuilder.EntitySet<ShipmentLoadMovement>("ShipmentLoadMovements");
        modelBuilder.EntitySet<ShipmentLoadComment>("ShipmentLoadsComments");
        modelBuilder.EntitySet<ShipmentLoadChangeLog>("ShipmentLoadsChangeLogs");
        modelBuilder.EntitySet<ShipmentLoadDischarge>("ShipmentLoadsDischarges");
        modelBuilder.EntitySet<ShipmentLoadDischargeItem>("ShipmentLoadsDischargesItems");
        modelBuilder.EntitySet<ShipmentLoadTransshipment>("ShipmentLoadsTransshipments");
        modelBuilder.EntitySet<ShipmentLoadPlannedPurchaseContract>("ShipmentLoadsPlannedPurchaseContracts");
        modelBuilder.EntitySet<ShipmentLoadPlannedSalesContract>("ShipmentLoadsPlannedSalesContracts");
        // [NotMapped] some do EDM tambem - sem este AddProperty o $select=ShrinkageQuantity
        // devolve 400 e a tela nao consegue mostrar a quebra de transporte da linha do transbordo.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(ShipmentLoadTransshipment))
            .AddProperty(typeof(ShipmentLoadTransshipment).GetProperty(nameof(ShipmentLoadTransshipment.ShrinkageQuantity)));
        modelBuilder.EntitySet<OwnershipTransfer>("OwnershipTransfers");
        modelBuilder.EntitySet<WarehouseReconciliation>("WarehouseReconciliations");
        modelBuilder.EntitySet<WarehouseReconciliationReason>("WarehouseReconciliationReasons");
        modelBuilder.EntitySet<WarehouseReconciliationAttachment>("WarehouseReconciliationAttachments");
        modelBuilder.EntitySet<StorageInvoice>("StorageInvoices");
        modelBuilder.EntitySet<SystemSetup>("SystemSetup");
        modelBuilder.EntitySet<UnitOfMeasureModel>("UnitsOfMeasure");
        modelBuilder.EntitySet<ItemModel>("Items");

        // Qualquer produto ativo, de qualquer grupo: value help da linha de "outra compra" (spec 2026-10-17 §2).
        modelBuilder.Function("ActiveItems").ReturnsCollectionFromEntitySet<ItemModel>("Items");

        // Parametros como string: datas yyyy-MM-dd e enum pelo nome; vazio/null = sem filtro.
        var royaltyBalanceTotals = modelBuilder.Function("RoyaltyBalanceTotals");
        royaltyBalanceTotals.Parameter<string>("FromDate").Optional();
        royaltyBalanceTotals.Parameter<string>("ToDate").Optional();
        royaltyBalanceTotals.Parameter<string>("CardCode").Optional();
        royaltyBalanceTotals.Parameter<string>("OriginCode").Optional();
        royaltyBalanceTotals.Parameter<string>("ItemCode").Optional();
        royaltyBalanceTotals.Parameter<string>("Situation").Optional();
        royaltyBalanceTotals.Parameter<string>("StorageAddressCode").Optional();
        royaltyBalanceTotals.Parameter<string>("Scope").Optional();
        royaltyBalanceTotals.ReturnsCollection<RoyaltyBalanceTotal>();

        var itemsGetComplement = modelBuilder.Function("ItemsGetComplement");
        itemsGetComplement.Parameter<string>("ItemCode");
        itemsGetComplement.Returns<ItemComplementDto>();

        // Os dois campos do complemento sao opcionais: limpar o complemento e operacao valida.
        // Parametro opcional chega NULO no controller — ver o <remarks> de ItemsSetComplementController.
        var itemsSetComplement = modelBuilder.Action("ItemsSetComplement");
        itemsSetComplement.Parameter<string>("ItemCode");
        itemsSetComplement.Parameter<string>("CommercialUnitOfMeasureCode").Optional();
        // double, NAO decimal: o UI5 v4 serializa Edm.Decimal como STRING e o desserializador do
        // OData recusa o corpo inteiro com um 400 que nao nomeia o campo ("The parameters field
        // is required"), como se nenhum parametro tivesse chegado.
        itemsSetComplement.Parameter<double?>("CommercialFactor").Optional();
        // Opcional: omitido, mantém o valor atual (o diálogo de faturamento não envia este campo).
        itemsSetComplement.Parameter<bool>("ControlsRoyalties").Optional();
        // Unidade tributável de exportação (spec 2026-10-14 §2). Omitidos = mantém; fator double pelo mesmo motivo acima.
        itemsSetComplement.Parameter<string>("TaxableUnitOfMeasureCode").Optional();
        itemsSetComplement.Parameter<double?>("TaxableFactor").Optional();
        itemsSetComplement.Returns<ItemComplementDto>();

        var salesContractsGetFiscalComplement = modelBuilder.Function("SalesContractsGetFiscalComplement");
        salesContractsGetFiscalComplement.Parameter<Guid>("Key");
        salesContractsGetFiscalComplement.Returns<SalesContractFiscalComplementDto>();

        var salesContractsSetFiscalComplement = modelBuilder.Action("SalesContractsSetFiscalComplement");
        salesContractsSetFiscalComplement.Parameter<Guid>("Key");
        salesContractsSetFiscalComplement.Parameter<int?>("UsageCode").Optional();
        salesContractsSetFiscalComplement.Parameter<int?>("PaymentConditionCode").Optional();
        salesContractsSetFiscalComplement.Parameter<string>("AdditionalInfo").Optional();
        salesContractsSetFiscalComplement.Parameter<string>("CustomerOrderNumber").Optional();
        salesContractsSetFiscalComplement.Parameter<string>("CustomerOrderItem").Optional();
        salesContractsSetFiscalComplement.Returns<SalesContractFiscalComplementDto>();

        var warehousesGetComplement = modelBuilder.Function("WarehousesGetComplement");
        warehousesGetComplement.Parameter<string>("WarehouseCode");
        warehousesGetComplement.Returns<WarehouseComplementDto>();

        // Sem parâmetro: o value help de contrato da transferência de titularidade precisa do
        // conjunto de armazéns próprios para filtrar os contratos pelo local de entrega.
        modelBuilder.Function("WarehousesGetOwnComplements")
            .ReturnsCollection<WarehouseComplementDto>();

        // Flags opcionais: ausente vale false, mesmo significado de "sem registro de complemento".
        // Parametro opcional chega NULO no controller — ver o <remarks> do controller da action.
        var warehousesSetComplement = modelBuilder.Action("WarehousesSetComplement");
        warehousesSetComplement.Parameter<string>("WarehouseCode");
        warehousesSetComplement.Parameter<bool?>("IsParticipant").Optional();
        warehousesSetComplement.Parameter<bool?>("IsOwn").Optional();
        warehousesSetComplement.Parameter<string>("Notes").Optional();
        warehousesSetComplement.Returns<WarehouseComplementDto>();
        modelBuilder.EntitySet<AgentModel>("Agents");
        modelBuilder.EntitySet<BusinessPartnerModel>("BusinessPartners");
        modelBuilder.EntityType<AddressModel>().HasKey(x => new { x.AddressName, x.AdresType, x.CardCode });
        modelBuilder.EntitySet<TruckScale>("TruckScales");
        modelBuilder.EntitySet<UserTruckScale>("UserTruckScales");
        modelBuilder.EntitySet<MenuItem>("MenuItems");
        modelBuilder.EntitySet<User>("Users");
        // O segredo e a foto nunca trafegam pelo OData: o hash não deve ser legível nem gravável,
        // e o blob da foto tem endpoint próprio (/security/users/me/photo).
        modelBuilder.EntityType<User>().Ignore(u => u.PasswordHash);
        modelBuilder.EntityType<User>().Ignore(u => u.PhotoContent);
        modelBuilder.EntityType<User>().Ignore(u => u.PhotoContentType);
        // A senha em claro é [NotMapped] (não é coluna), e a convenção do
        // ODataConventionModelBuilder TAMBÉM a tira do EDM — sem esta linha a tela de novo
        // usuário quebra no binding e o POST nunca leva a senha. Vai só na ida: ao ler, o EF
        // devolve sempre nulo, e o hash continua fora do EDM pelo Ignore acima.
        modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(User))
            .AddProperty(typeof(User).GetProperty(nameof(User.Password)));
        modelBuilder.EntitySet<UserProfile>("UsersProfiles");
        // A navegação para a empresa fica fora do EDM: a string de conexão (com a senha do banco)
        // nunca pode sair pela navegação ($expand=Company) do perfil do usuário.
        modelBuilder.EntityType<UserProfile>().Ignore(p => p.Company);
        modelBuilder.EntitySet<Profile>("Profiles");
        modelBuilder.EntitySet<ProfileRole>("ProfilesRoles");
        modelBuilder.EntitySet<Role>("Roles");
        modelBuilder.EntitySet<RolePermission>("RolesPermissions");
        modelBuilder.EntitySet<RoleMenu>("RolesMenus");
        modelBuilder.EntitySet<Permission>("Permissions");
        
        var systemSetupGetActive = modelBuilder.Function("SystemSetupGetActive");
        systemSetupGetActive.Returns<IActionResult>();
        
        var docNumberGetInfoByTransaction = 
            modelBuilder.Function("DocNumberGetInfoByTransaction");
        docNumberGetInfoByTransaction.Parameter<string>("Transaction");
        docNumberGetInfoByTransaction.Returns<IActionResult>();
        
        var shippingTransactionCreate = modelBuilder.Action("ShippingTransactionsCreate");
        shippingTransactionCreate.Parameter<Guid?>("PurchaseContractKey").Optional();
        shippingTransactionCreate.EntityParameter<StorageTransaction>("StorageTransaction");
        shippingTransactionCreate.Returns<IActionResult>();
        
        var storageEntryTransactionCreate = modelBuilder.Action("StorageEntryTransactionsCreate");
        storageEntryTransactionCreate.Parameter<Guid>("PurchaseContractKey");
        storageEntryTransactionCreate.Parameter<string>("StorageAddressCode");
        storageEntryTransactionCreate.EntityParameter<StorageTransaction>("StorageTransaction");
        storageEntryTransactionCreate.Returns<IActionResult>();

        var storageEntryTransactionCancel = modelBuilder.Action("StorageEntryTransactionsCancel");
        storageEntryTransactionCancel.Parameter<Guid>("Key");
        storageEntryTransactionCancel.Returns<IActionResult>();

        var royaltyWriteOffsCreate = modelBuilder.Action("RoyaltyWriteOffsCreate");
        royaltyWriteOffsCreate.Parameter<string>("WriteOffDate");
        royaltyWriteOffsCreate.Parameter<string>("ItsId");
        royaltyWriteOffsCreate.Parameter<string>("TaxId");
        royaltyWriteOffsCreate.Parameter<string>("Name");
        royaltyWriteOffsCreate.Parameter<string>("Comments").Optional();
        royaltyWriteOffsCreate.CollectionParameter<Guid>("StorageTransactionKeys");
        // double, não decimal: o UI5 v4 serializa Edm.Decimal como string.
        royaltyWriteOffsCreate.CollectionParameter<double>("Weights");
        royaltyWriteOffsCreate.Returns<IActionResult>();

        var royaltyWriteOffsCancel = modelBuilder.Action("RoyaltyWriteOffsCancel");
        royaltyWriteOffsCancel.Parameter<Guid>("Key");
        royaltyWriteOffsCancel.Returns<IActionResult>();

        var storageTransactionsConfirmed = modelBuilder.Action("StorageTransactionsConfirmed");
        storageTransactionsConfirmed.Parameter<Guid>("Key");
        storageTransactionsConfirmed.Returns<IActionResult>();
        
        var storageTransactionsCancel = modelBuilder.Action("StorageTransactionsCancel");
        storageTransactionsCancel.Parameter<Guid>("Key");
        storageTransactionsCancel.Returns<IActionResult>();
        
         var storageTransactionsReverse = modelBuilder.Action("StorageTransactionsReverse");
         storageTransactionsReverse.Parameter<Guid>("Key");
         storageTransactionsReverse.Returns<IActionResult>();
        
        var storageTransactionsCopy = modelBuilder.Action("StorageTransactionsCopy");
        storageTransactionsCopy.Parameter<Guid>("Key");
        storageTransactionsCopy.Returns<IActionResult>();
        
        var salesContractCopy = modelBuilder.Action("SalesContractsCopy");
        salesContractCopy.Parameter<Guid>("Key");
        salesContractCopy.Returns<IActionResult>();
        
        var salesContractsWithdrawApproval =  modelBuilder.Action("SalesContractsWithdrawApproval");
        salesContractsWithdrawApproval.Parameter<Guid>("Key");
        salesContractsWithdrawApproval.Returns<IActionResult>();
        
        var salesContractsSendApproval =  modelBuilder.Action("SalesContractsSendApproval");
        salesContractsSendApproval.Parameter<Guid>("Key");
        salesContractsSendApproval.Returns<IActionResult>();
        
        var salesContractsApproval = modelBuilder.Action("SalesContractsApproval");
        salesContractsApproval.Parameter<Guid>("Key");
        salesContractsApproval.Parameter<string>("Comments");
        salesContractsApproval.Returns<IActionResult>();
        
        var salesContractsReject = modelBuilder.Action("SalesContractsReject");
        salesContractsReject.Parameter<Guid>("Key");
        salesContractsReject.Parameter<string>("Comments");
        salesContractsReject.Returns<IActionResult>();
        
        var salesContractsCancel = modelBuilder.Action("SalesContractsCancel");
        salesContractsCancel.Parameter<Guid>("Key");
        salesContractsCancel.Parameter<string>("Comments");
        salesContractsCancel.Returns<IActionResult>();
        
        var salesContractsAttachmentUpload = modelBuilder.Action("SalesContractsAttachmentUpload");
        salesContractsAttachmentUpload.Parameter<Guid>("ContractKey");
        salesContractsAttachmentUpload.Parameter<string>("Description");
        salesContractsAttachmentUpload.Parameter<string>("File");
        salesContractsAttachmentUpload.Parameter<string>("FileName");
        salesContractsAttachmentUpload.Parameter<string>("ContentType");
        salesContractsAttachmentUpload.Returns<IActionResult>();
        
        var salesContractsAttachmentDownload = modelBuilder.Function("SalesContractsAttachmentsDownload");
        salesContractsAttachmentDownload.Parameter<Guid>("Key");
        salesContractsAttachmentDownload.Returns<IActionResult>();
        
        var salesContractsAttachmentsListByContract = modelBuilder.Function("SalesContractsAttachmentsListByContract");
        salesContractsAttachmentsListByContract.Parameter<Guid>("ContractKey");
        salesContractsAttachmentsListByContract.Returns<ActionResult<ICollection<PurchaseContractAttachmentsDto>>>();
        
        var salesContractsGetTotals = modelBuilder.Function("SalesContractsGetTotals");
        salesContractsGetTotals.Parameter<Guid>("key");
        salesContractsGetTotals.Returns<SalesContractTotalsResponseDto>();
        
        var salesContractsGetAllocationsByContract = modelBuilder.Function("SalesContractsGetAllocationsByContract");
        salesContractsGetAllocationsByContract.Parameter<Guid>("SalesContractKey");
        salesContractsGetAllocationsByContract.Returns<ICollection<SalesContractsGetAllocationsByContractDto>>();
        
        var storageAddressesTotal = modelBuilder.Function("StorageAddressesTotals");
        storageAddressesTotal.Parameter<string>("code");
        storageAddressesTotal.Returns<IActionResult>();
        
        var storageAddressesListOpenedByItem = modelBuilder.Function("StorageAddressesListOpenedByItem");
        storageAddressesListOpenedByItem.Parameter<string>("Code");
        storageAddressesListOpenedByItem.Returns<IActionResult>();

        var storageAddressesReprocessing = modelBuilder.Action("StorageAddressesReprocessing");
        storageAddressesReprocessing.Parameter<string>("Code");
        storageAddressesReprocessing.Parameter<DateTime>("FromDate");
        storageAddressesReprocessing.Parameter<DateTime>("ToDate");
        storageAddressesReprocessing.Returns<IActionResult>();
        
        // Encerramento do lote: a data é o último dia calculado (ver StorageAddressCalculationScope).
        var storageAddressesClose = modelBuilder.Action("StorageAddressesClose");
        storageAddressesClose.Parameter<string>("Code");
        storageAddressesClose.Parameter<DateOnly>("ClosingDate");
        storageAddressesClose.Returns<IActionResult>();

        var storageAddressesReopen = modelBuilder.Action("StorageAddressesReopen");
        storageAddressesReopen.Parameter<string>("Code");
        storageAddressesReopen.Returns<IActionResult>();

        var storageAddressesDailyCalculationJob = modelBuilder.Action("StorageAddressesDailyCalculationJob");
        storageAddressesDailyCalculationJob.Parameter<string>("ProcessingDate");
        storageAddressesDailyCalculationJob.Returns<IActionResult>();
        
        var purchaseContractsGetAllocationsByContract = modelBuilder.Function("PurchaseContractsGetAllocationsByContract");
        purchaseContractsGetAllocationsByContract.Parameter<Guid>("PurchaseContractKey");
        purchaseContractsGetAllocationsByContract.Returns<ICollection<PurchaseContractAllocationsByContractDto>>();
        
        var purchaseContractsGetAvaiablesList = modelBuilder.Function("PurchaseContractsGetAvaiablesList");
        purchaseContractsGetAvaiablesList.Parameter<string>("CardCode");
        purchaseContractsGetAvaiablesList.Parameter<string>("ItemCode");
        purchaseContractsGetAvaiablesList.Returns<ICollection<PurchaseContractDto>>();

        // Mesma lista a partir do romaneio: perna de Expedição recebe só o contrato da liberação.
        var purchaseContractsGetAvaiablesListForTransaction =
            modelBuilder.Function("PurchaseContractsGetAvaiablesListForTransaction");
        purchaseContractsGetAvaiablesListForTransaction.Parameter<Guid>("StorageTransactionKey");
        purchaseContractsGetAvaiablesListForTransaction.Returns<ICollection<PurchaseContractDto>>();

        var purchaseContractsGetShipmentReleasesAvailable = modelBuilder.Function("PurchaseContractsGetShipmentReleasesAvailable");
        purchaseContractsGetShipmentReleasesAvailable.Returns<PurchaseContract>();
        
        // Sem parâmetros: a chamada precisa dos parênteses tanto na rota quanto no bindContext do
        // cliente ("/UsersSyncFromSap(...)"), senão o UI5 monta uma URL que o OData não reconhece.
        var usersSyncFromSap = modelBuilder.Action("UsersSyncFromSap");
        usersSyncFromSap.Returns<IActionResult>();

        var notificationOutboxResend = modelBuilder.Action("NotificationOutboxResend");
        notificationOutboxResend.Parameter<Guid>("Key");
        notificationOutboxResend.Returns<IActionResult>();

        var purchaseContractsApproval = modelBuilder.Action("PurchaseContractsApproval");
        purchaseContractsApproval.Parameter<Guid>("Key");
        purchaseContractsApproval.Parameter<string>("Comments");
        purchaseContractsApproval.Returns<IActionResult>();
        
        var purchaseContractsReject = modelBuilder.Action("PurchaseContractsReject");
        purchaseContractsReject.Parameter<Guid>("Key");
        purchaseContractsReject.Parameter<string>("Comments");
        purchaseContractsReject.Returns<IActionResult>();
        
        var purchaseContractsCancel = modelBuilder.Action("PurchaseContractsCancel");
        purchaseContractsCancel.Parameter<Guid>("Key");
        purchaseContractsCancel.Parameter<string>("Comments");
        purchaseContractsCancel.Returns<IActionResult>();
        
        var purchaseContractsCreateAllocation = modelBuilder.Action("PurchaseContractsCreateAllocation");
        purchaseContractsCreateAllocation.Parameter<Guid>("PurchaseContractKey");
        purchaseContractsCreateAllocation.Parameter<Guid>("StorageTransactionKey");
        purchaseContractsCreateAllocation.Parameter<decimal>("Volume");
        purchaseContractsCreateAllocation.Returns<IActionResult>();
        
        // Volume é double (decimal editável chega como string e é recusado); o controller converte.
        var purchaseTransactionsChangeSupplier = modelBuilder.Action("PurchaseTransactionsChangeSupplier");
        purchaseTransactionsChangeSupplier.Parameter<Guid>("StorageTransactionKey");
        purchaseTransactionsChangeSupplier.Parameter<Guid>("PurchaseContractKey");
        purchaseTransactionsChangeSupplier.Parameter<double>("Volume");
        purchaseTransactionsChangeSupplier.Parameter<string>("Reason").Nullable = true;
        purchaseTransactionsChangeSupplier.Returns<IActionResult>();

        var purchaseContractsDeleteAllocation = modelBuilder.Action("PurchaseContractsDeleteAllocation");
        purchaseContractsDeleteAllocation.Parameter<Guid>("Key");
        purchaseContractsDeleteAllocation.Returns<IActionResult>();

        var purchaseContractsRecalculateBalance = modelBuilder.Action("PurchaseContractsRecalculateBalance");
        purchaseContractsRecalculateBalance.Parameter<Guid>("Key");
        purchaseContractsRecalculateBalance.Returns<PurchaseContractRecalcResultDto>();

        var purchaseContractsRecalculateAllBalances = modelBuilder.Action("PurchaseContractsRecalculateAllBalances");
        purchaseContractsRecalculateAllBalances.Returns<PurchaseContractRecalcAllResultDto>();

        var purchaseContractsClose = modelBuilder.Action("PurchaseContractsClose");
        purchaseContractsClose.Parameter<Guid>("Key");
        purchaseContractsClose.Returns<IActionResult>();

        // Situação de assinatura como action: o PATCH do cabeçalho só aceita contrato em rascunho,
        // e este campo vale em qualquer status. O parâmetro é string (e não o enum) de propósito —
        // parâmetro não primitivo em action tem histórico de quebrar só pela tela; o controller faz
        // o parse. Nulo/vazio limpa o campo.
        var purchaseContractsSetSignatureStatus = modelBuilder.Action("PurchaseContractsSetSignatureStatus");
        purchaseContractsSetSignatureStatus.Parameter<Guid>("Key");
        purchaseContractsSetSignatureStatus.Parameter<string>("SignatureStatus").Nullable = true;
        purchaseContractsSetSignatureStatus.Returns<IActionResult>();

        // Liberação de pagamento (GAC-1188): ações fora do PATCH porque valem em qualquer status.
        // Enum como string pelo mesmo motivo da situação de assinatura; nulo/vazio limpa a situação.
        var purchaseContractsSetPaymentReleaseStatus = modelBuilder.Action("PurchaseContractsSetPaymentReleaseStatus");
        purchaseContractsSetPaymentReleaseStatus.Parameter<Guid>("Key");
        purchaseContractsSetPaymentReleaseStatus.Parameter<string>("PaymentReleaseStatus").Nullable = true;
        purchaseContractsSetPaymentReleaseStatus.Returns<IActionResult>();

        var purchaseContractsSetEarlyPaymentAuthorized = modelBuilder.Action("PurchaseContractsSetEarlyPaymentAuthorized");
        purchaseContractsSetEarlyPaymentAuthorized.Parameter<Guid>("Key");
        purchaseContractsSetEarlyPaymentAuthorized.Parameter<bool>("Authorized");
        purchaseContractsSetEarlyPaymentAuthorized.Returns<IActionResult>();

        var purchaseContractsSetDepartmentRelease = modelBuilder.Action("PurchaseContractsSetDepartmentRelease");
        purchaseContractsSetDepartmentRelease.Parameter<Guid>("Key");
        purchaseContractsSetDepartmentRelease.Parameter<string>("Department").Nullable = true;
        purchaseContractsSetDepartmentRelease.Parameter<bool>("Released");
        purchaseContractsSetDepartmentRelease.Parameter<string>("Reason").Nullable = true;
        purchaseContractsSetDepartmentRelease.Returns<IActionResult>();

        // Criação de fixação como action (e não POST na navegação): o frontend invoca
        // pelo ODataModel e a linha nova aparece sem recarregar a rota.
        var priceFixationCreate = modelBuilder.Action("PurchaseContractsPriceFixationCreate");
        priceFixationCreate.Parameter<Guid>("PurchaseContractKey");
        priceFixationCreate.EntityParameter<PurchaseContractPriceFixation>("Fixation");
        priceFixationCreate.Returns<IActionResult>();

        // Exclusão de fixação em aprovação como action. Key é a chave da FIXAÇÃO.
        var priceFixationDelete = modelBuilder.Action("PurchaseContractsPriceFixationDelete");
        priceFixationDelete.Parameter<Guid>("Key");
        priceFixationDelete.Returns<IActionResult>();

        // Fixação de preço: aprovação/rejeição pela diretoria e estorno de confirmada.
        // O parâmetro Key é a chave da FIXAÇÃO, não a do contrato.
        var priceFixationApproval = modelBuilder.Action("PurchaseContractsPriceFixationApproval");
        priceFixationApproval.Parameter<Guid>("Key");
        priceFixationApproval.Parameter<string>("Comments");
        priceFixationApproval.Returns<IActionResult>();

        var priceFixationReject = modelBuilder.Action("PurchaseContractsPriceFixationReject");
        priceFixationReject.Parameter<Guid>("Key");
        priceFixationReject.Parameter<string>("Comments");
        priceFixationReject.Returns<IActionResult>();

        var priceFixationCancel = modelBuilder.Action("PurchaseContractsPriceFixationCancel");
        priceFixationCancel.Parameter<Guid>("Key");
        priceFixationCancel.Returns<IActionResult>();

        // Washout do contrato de compra. A criação recebe a entidade inteira, como a fixação; nas
        // demais, Key é a chave do WASHOUT, não a do contrato.
        var washoutCreate = modelBuilder.Action("PurchaseContractsWashoutCreate");
        washoutCreate.Parameter<Guid>("PurchaseContractKey");
        washoutCreate.EntityParameter<PurchaseContractWashout>("Washout");
        washoutCreate.Returns<IActionResult>();

        var washoutApproval = modelBuilder.Action("PurchaseContractsWashoutApproval");
        washoutApproval.Parameter<Guid>("Key");
        washoutApproval.Parameter<string>("Comments").Nullable = true;
        washoutApproval.Returns<IActionResult>();

        var washoutReject = modelBuilder.Action("PurchaseContractsWashoutReject");
        washoutReject.Parameter<Guid>("Key");
        washoutReject.Parameter<string>("Comments").Nullable = true;
        washoutReject.Returns<IActionResult>();

        var washoutReverse = modelBuilder.Action("PurchaseContractsWashoutReverse");
        washoutReverse.Parameter<Guid>("Key");
        washoutReverse.Parameter<string>("Reason").Nullable = true;
        washoutReverse.Returns<IActionResult>();

        var purchaseContractsReopen = modelBuilder.Action("PurchaseContractsReopen");
        purchaseContractsReopen.Parameter<Guid>("Key");
        purchaseContractsReopen.Returns<IActionResult>();
            
        var purchaseContractsAttachmentUpload = modelBuilder.Action("PurchaseContractsAttachmentUpload");
        purchaseContractsAttachmentUpload.Parameter<Guid>("ContractKey");
        purchaseContractsAttachmentUpload.Parameter<string>("Description");
        purchaseContractsAttachmentUpload.Parameter<string>("File");
        purchaseContractsAttachmentUpload.Parameter<string>("FileName");
        purchaseContractsAttachmentUpload.Parameter<string>("ContentType");
        purchaseContractsAttachmentUpload.Returns<IActionResult>();
        
        var purchaseContractsAttachmentDownload = modelBuilder.Function("PurchaseContractsAttachmentsDownload");
        purchaseContractsAttachmentDownload.Parameter<Guid>("Key");
        purchaseContractsAttachmentDownload.Returns<IActionResult>();
        
        var purchaseContractsAttachmentsListByContract = modelBuilder.Function("PurchaseContractsAttachmentsListByContract");
        purchaseContractsAttachmentsListByContract.Parameter<Guid>("ContractKey");
        purchaseContractsAttachmentsListByContract.Returns<ActionResult<ICollection<PurchaseContractAttachmentsDto>>>();
        
        var shipmentReleasesApprovation = modelBuilder.Action("ShipmentReleasesApprovation");
        shipmentReleasesApprovation.Parameter<Guid>("Key");
        shipmentReleasesApprovation.Returns<IActionResult>();
        
        var shipmentReleasesCancelation = modelBuilder.Action("ShipmentReleasesCancelation");
        shipmentReleasesCancelation.Parameter<Guid>("Key");
        shipmentReleasesCancelation.Parameter<string>("CancellationReason");
        shipmentReleasesCancelation.Returns<IActionResult>();
        
        var shipmentReleasesPause = modelBuilder.Action("ShipmentReleasesPause");
        shipmentReleasesPause.Parameter<Guid>("Key");
        shipmentReleasesPause.Returns<IActionResult>();
        
        var shipmentReleasesBalance = modelBuilder.Function("ShipmentReleasesGetBalance");
        shipmentReleasesBalance.Parameter<string>("ItemCode");
        shipmentReleasesBalance.Returns<ICollection<ShipmentRelesesBalanceResponseDto>>();
        
        var shipmentReleasesPurchaseContracts = modelBuilder.Function("ShipmentReleasesGetPurchaseContracts");
        shipmentReleasesPurchaseContracts.Parameter<string>("ItemCode");
        // Opcional: a troca de liberação (GAC-1177 v2) pesquisa o destino em QUALQUER armazém.
        shipmentReleasesPurchaseContracts.Parameter<string>("WarehouseCode").Optional();
        shipmentReleasesPurchaseContracts.Returns<ICollection<ShipmentRelesesPurchaseContractsResponseDto>>();

        var shipmentReleasesRecalculateBalance = modelBuilder.Action("ShipmentReleasesRecalculateBalance");
        shipmentReleasesRecalculateBalance.Parameter<Guid>("Key");
        shipmentReleasesRecalculateBalance.Returns<ShipmentReleaseRecalcResultDto>();

        var shipmentReleasesRecalculateAllBalances = modelBuilder.Action("ShipmentReleasesRecalculateAllBalances");
        shipmentReleasesRecalculateAllBalances.Returns<ShipmentReleaseRecalcAllResultDto>();

        var shipmentReleasesClose = modelBuilder.Action("ShipmentReleasesClose");
        shipmentReleasesClose.Parameter<Guid>("Key");
        shipmentReleasesClose.Returns<IActionResult>();

        var shipmentReleasesReopen = modelBuilder.Action("ShipmentReleasesReopen");
        shipmentReleasesReopen.Parameter<Guid>("Key");
        shipmentReleasesReopen.Returns<IActionResult>();

        // ===== Liberações de entrega de VENDA (SalesShipmentRelease) =====
        var salesShipmentReleasesApprovation = modelBuilder.Action("SalesShipmentReleasesApprovation");
        salesShipmentReleasesApprovation.Parameter<Guid>("Key");
        salesShipmentReleasesApprovation.Returns<IActionResult>();

        // Formulário da Logística: só Key, produto, unidade, placa, filial e armazém são de
        // fato exigidos pelo serviço. Os demais entram Optional porque a carga é planejamento —
        // a Logística grava o que sabe no momento.
        var shipmentLoadsCreate = modelBuilder.Action("ShipmentLoadsCreate");
        shipmentLoadsCreate.Parameter<string>("BranchCode");
        // Numeração: série escolhida e, se manual, o código digitado. Ausentes = série padrão.
        shipmentLoadsCreate.Parameter<Guid?>("DocNumberKey").Optional();
        shipmentLoadsCreate.Parameter<string>("Code").Optional();
        // GAC-1175: Normal ou Removal, como STRING — enum em parâmetro de action segue a mesma
        // regra de ShipmentLoadsRefuse.Destination. Só existe aqui: o tipo é imutável depois da
        // criação, então ShipmentLoadsUpdate não o recebe.
        shipmentLoadsCreate.Parameter<string>("LoadType").Optional();
        shipmentLoadsCreate.Parameter<DateTime>("LoadDate").Optional();
        shipmentLoadsCreate.Parameter<string>("TruckCode");
        shipmentLoadsCreate.Parameter<string>("TruckDriverCode").Optional();
        shipmentLoadsCreate.Parameter<string>("TruckDriverName").Optional();
        shipmentLoadsCreate.Parameter<string>("CarrierCardCode").Optional();
        shipmentLoadsCreate.Parameter<string>("CarrierName").Optional();
        shipmentLoadsCreate.Parameter<string>("ItemCode");
        shipmentLoadsCreate.Parameter<string>("ItemName").Optional();
        shipmentLoadsCreate.Parameter<string>("UnitOfMeasureCode");
        shipmentLoadsCreate.Parameter<string>("WarehouseCode");
        shipmentLoadsCreate.Parameter<string>("WarehouseName").Optional();
        shipmentLoadsCreate.Parameter<string>("CardCode").Optional();
        shipmentLoadsCreate.Parameter<string>("CardName").Optional();
        shipmentLoadsCreate.Parameter<bool>("HasExcess").Optional();
        // Edm.Double, NUNCA Edm.Decimal: decimal faz parse para string no cliente e o backend
        // devolve 400 sem nomear o campo.
        shipmentLoadsCreate.Parameter<double>("FreightPrice").Optional();
        shipmentLoadsCreate.Parameter<string>("Comments").Optional();
        // GAC-1226 parte B: placas das carretas, texto livre (até 60). Ausente no update mantém o gravado.
        shipmentLoadsCreate.Parameter<string>("TrailerPlates").Optional();
        shipmentLoadsCreate.Returns<IActionResult>();

        var shipmentLoadsUpdate = modelBuilder.Action("ShipmentLoadsUpdate");
        shipmentLoadsUpdate.Parameter<Guid>("Key");
        shipmentLoadsUpdate.Parameter<string>("BranchCode");
        shipmentLoadsUpdate.Parameter<DateTime>("LoadDate").Optional();
        shipmentLoadsUpdate.Parameter<string>("TruckCode");
        shipmentLoadsUpdate.Parameter<string>("TruckDriverCode").Optional();
        shipmentLoadsUpdate.Parameter<string>("TruckDriverName").Optional();
        shipmentLoadsUpdate.Parameter<string>("CarrierCardCode").Optional();
        shipmentLoadsUpdate.Parameter<string>("CarrierName").Optional();
        shipmentLoadsUpdate.Parameter<string>("ItemCode");
        shipmentLoadsUpdate.Parameter<string>("ItemName").Optional();
        shipmentLoadsUpdate.Parameter<string>("UnitOfMeasureCode");
        shipmentLoadsUpdate.Parameter<string>("WarehouseCode");
        shipmentLoadsUpdate.Parameter<string>("WarehouseName").Optional();
        shipmentLoadsUpdate.Parameter<string>("CardCode").Optional();
        shipmentLoadsUpdate.Parameter<string>("CardName").Optional();
        shipmentLoadsUpdate.Parameter<bool>("HasExcess").Optional();
        shipmentLoadsUpdate.Parameter<double>("FreightPrice").Optional();
        shipmentLoadsUpdate.Parameter<string>("Comments").Optional();
        // GAC-1226 parte B: placas das carretas, texto livre (até 60). Ausente no update mantém o gravado.
        shipmentLoadsUpdate.Parameter<string>("TrailerPlates").Optional();
        shipmentLoadsUpdate.Returns<IActionResult>();

        var shipmentLoadsAttach = modelBuilder.Action("ShipmentLoadsAttachTransactions");
        shipmentLoadsAttach.Parameter<Guid>("Key");
        shipmentLoadsAttach.CollectionParameter<Guid>("StorageTransactionKeys");
        // GAC-1181: presente, a saída vinculada assume o papel de saída do transbordo (fecha a
        // linha aberta por ShipmentLoadsTransshipmentStart/Refuse). Optional: o vínculo comum,
        // sem transbordo envolvido, continua sendo o caminho mais frequente.
        shipmentLoadsAttach.Parameter<Guid?>("TransshipmentKey").Optional();
        shipmentLoadsAttach.Returns<IActionResult>();

        // Peça 2 (2026-10-06): "Expedir" no detalhe da carga — expedição + vínculo numa transação só.
        // ⚠️ Edm.Double no peso, nunca Edm.Decimal (o cliente serializaria como string e o 400 não nomeia o campo).
        var shipmentLoadsShip = modelBuilder.Action("ShipmentLoadsShip");
        shipmentLoadsShip.Parameter<Guid>("Key");
        shipmentLoadsShip.Parameter<Guid>("ShipmentReleaseKey");
        shipmentLoadsShip.Parameter<string>("WarehouseCode");
        shipmentLoadsShip.Parameter<string>("TruckDriverCode");
        shipmentLoadsShip.Parameter<DateTimeOffset>("TransactionDate");
        shipmentLoadsShip.Parameter<double>("GrossWeight");
        shipmentLoadsShip.Parameter<string>("Comments").Optional();
        // Situação de royalty da compra (nome do enum); vazio = padrão do armazém participante.
        shipmentLoadsShip.Parameter<string>("RoyaltySituation").Optional();
        shipmentLoadsShip.Parameter<string>("RoyaltyTestCode").Optional();
        shipmentLoadsShip.Returns<IActionResult>();

        // GAC-1226: vincula NFs do SAP à carga. SapDocEntries é Collection(Edm.Int32) (DocEntry do OINV);
        // rodada 2: uma ou mais NFs, um documento de saída por NF, tudo ou nada.
        var shipmentLoadsLinkSapInvoice = modelBuilder.Action("ShipmentLoadsLinkSapInvoice");
        shipmentLoadsLinkSapInvoice.Parameter<Guid>("Key");
        shipmentLoadsLinkSapInvoice.CollectionParameter<int>("SapDocEntries");
        shipmentLoadsLinkSapInvoice.Parameter<Guid>("SalesShipmentReleaseKey");
        // GAC-1226: o usuário aceitou o alerta de divergência; ausente = falso.
        shipmentLoadsLinkSapInvoice.Parameter<bool>("ConfirmDivergence").Optional();
        shipmentLoadsLinkSapInvoice.Returns<IActionResult>();

        // GAC-1226: desfaz o vínculo cancelando todos os documentos da carga ligados a NFs do SAP.
        var shipmentLoadsUnlinkSapInvoices = modelBuilder.Action("ShipmentLoadsUnlinkSapInvoices");
        shipmentLoadsUnlinkSapInvoices.Parameter<Guid>("Key");
        shipmentLoadsUnlinkSapInvoices.Returns<IActionResult>();

        var shipmentLoadsDetach = modelBuilder.Action("ShipmentLoadsDetachTransactions");
        shipmentLoadsDetach.Parameter<Guid>("Key");
        shipmentLoadsDetach.CollectionParameter<Guid>("StorageTransactionKeys");
        shipmentLoadsDetach.Returns<IActionResult>();

        var shipmentLoadsComplete = modelBuilder.Action("ShipmentLoadsComplete");
        shipmentLoadsComplete.Parameter<Guid>("Key");
        shipmentLoadsComplete.Returns<IActionResult>();

        var shipmentLoadsReopen = modelBuilder.Action("ShipmentLoadsReopen");
        shipmentLoadsReopen.Parameter<Guid>("Key");
        shipmentLoadsReopen.Returns<IActionResult>();

        // Dispensar o aviso fiscal da carga (GAC-1226 §8), com log.
        var shipmentLoadsDismissFiscalAlert = modelBuilder.Action("ShipmentLoadsDismissFiscalAlert");
        shipmentLoadsDismissFiscalAlert.Parameter<Guid>("Key");
        shipmentLoadsDismissFiscalAlert.Returns<IActionResult>();

        var shipmentLoadsDelete = modelBuilder.Action("ShipmentLoadsDelete");
        shipmentLoadsDelete.Parameter<Guid>("Key");
        shipmentLoadsDelete.Returns<IActionResult>();

        var shipmentLoadsCancel = modelBuilder.Action("ShipmentLoadsCancel");
        shipmentLoadsCancel.Parameter<Guid>("Key");
        shipmentLoadsCancel.Parameter<string>("CancellationReason");
        shipmentLoadsCancel.Returns<IActionResult>();

        var shipmentLoadsCommentCreate = modelBuilder.Action("ShipmentLoadsCommentCreate");
        shipmentLoadsCommentCreate.Parameter<Guid>("LoadKey");
        shipmentLoadsCommentCreate.Parameter<string>("Text");
        shipmentLoadsCommentCreate.Returns<IActionResult>();

        var shipmentLoadsCommentUpdate = modelBuilder.Action("ShipmentLoadsCommentUpdate");
        shipmentLoadsCommentUpdate.Parameter<Guid>("Key");
        shipmentLoadsCommentUpdate.Parameter<string>("Text");
        shipmentLoadsCommentUpdate.Returns<IActionResult>();

        var shipmentLoadsCommentDelete = modelBuilder.Action("ShipmentLoadsCommentDelete");
        shipmentLoadsCommentDelete.Parameter<Guid>("Key");
        shipmentLoadsCommentDelete.Returns<IActionResult>();

        // GAC-1185. ContractType viaja como string ("Purchase" | "Sales"); Quantity e Double
        // anulavel (decimal nao serve em parametro de action).
        var shipmentLoadsPlannedContractAdd = modelBuilder.Action("ShipmentLoadsPlannedContractAdd");
        shipmentLoadsPlannedContractAdd.Parameter<Guid>("LoadKey");
        shipmentLoadsPlannedContractAdd.Parameter<string>("ContractType");
        // Rodada 2: a tela escolhe a LIBERACAO (de embarque ou de entrega, conforme ContractType)
        // e o servidor deriva o contrato dela.
        shipmentLoadsPlannedContractAdd.Parameter<Guid>("ReleaseKey");
        shipmentLoadsPlannedContractAdd.Parameter<double?>("Quantity");
        shipmentLoadsPlannedContractAdd.Parameter<string>("Notes");
        shipmentLoadsPlannedContractAdd.Returns<IActionResult>();

        var shipmentLoadsPlannedContractRemove = modelBuilder.Action("ShipmentLoadsPlannedContractRemove");
        shipmentLoadsPlannedContractRemove.Parameter<string>("ContractType");
        shipmentLoadsPlannedContractRemove.Parameter<Guid>("Key");
        shipmentLoadsPlannedContractRemove.Returns<IActionResult>();

        var shipmentLoadsRecalculateInvoiced = modelBuilder.Action("ShipmentLoadsRecalculateInvoiced");
        shipmentLoadsRecalculateInvoiced.Parameter<Guid>("Key");
        shipmentLoadsRecalculateInvoiced.Returns<IActionResult>();

        // Recusa/devolução de carga.
        //
        // Arrays PARALELOS (chaves + quantidades, mesma ordem) em vez de um tipo complexo:
        // CollectionParameter<Guid> tem precedente PROVADO em ShipmentLoadsAttachTransactions e
        // chega ao controller como IEnumerable<Guid>, enquanto uma coleção de tipo complexo
        // chegaria como EdmComplexObjectCollection, que os helpers deste projeto não leem.
        //
        // ⚠️ Edm.Double nas quantidades, NUNCA Edm.Decimal: decimal faz o cliente serializar o
        // número como string e o backend devolve 400 que não nomeia o campo.
        //
        // Destination como STRING ("Rebilling" | "Warehouse" | "Transshipment" | "TransitLoss") e não enum: não há
        // precedente de enum em parâmetro de action neste EDM, e o tratamento de enum do UI5 em
        // OData v4 é justamente uma das armadilhas que só aparecem no navegador.
        var shipmentLoadsRefuse = modelBuilder.Action("ShipmentLoadsRefuse");
        shipmentLoadsRefuse.Parameter<Guid>("Key");
        shipmentLoadsRefuse.CollectionParameter<Guid>("SalesInvoiceKeys");
        shipmentLoadsRefuse.CollectionParameter<double>("Quantities");
        shipmentLoadsRefuse.Parameter<string>("Destination");
        shipmentLoadsRefuse.Parameter<string>("DestinationWarehouseCode").Optional();
        shipmentLoadsRefuse.Parameter<string>("Reason");
        // GAC-1213: tipo da quebra de trajeto, com o NOME do enum ("Damage" | "Accident" | "Theft" |
        // "Other"). OPCIONAL: só o destino TransitLoss o usa, e o ODataParameterReader recusa o
        // payload que não traga todo parâmetro não-opcional.
        shipmentLoadsRefuse.Parameter<string>("TransitLossReason").Optional();
        shipmentLoadsRefuse.Returns<IActionResult>();

        // Recusa em dois tempos (spec 2026-10-09).
        var shipmentLoadsCancelRefusal = modelBuilder.Action("ShipmentLoadsCancelRefusal");
        shipmentLoadsCancelRefusal.Parameter<Guid>("Key");
        shipmentLoadsCancelRefusal.Returns<IActionResult>();

        // Tickets de descarga e anexos da carga (GAC-1171).
        //
        // ⚠️ DischargeDate como string e Quantity como double de propósito: Edm.Date e
        // Edm.Decimal em parâmetro de action já devolveram 400 sem nomear o campo neste projeto.
        // double tem precedente PROVADO em ShipmentLoadsRefuse.
        var shipmentLoadsDischargeCreate = modelBuilder.Action("ShipmentLoadsDischargeCreate");
        shipmentLoadsDischargeCreate.Parameter<Guid>("LoadKey");
        // GAC-1171 (rateio): o rateio viaja em arrays PARALELOS (linha da nota + peso), mesmo
        // precedente PROVADO de ShipmentLoadsRefuse. A nota não viaja: o servidor a resolve pela linha.
        shipmentLoadsDischargeCreate.CollectionParameter<Guid>("SalesInvoiceItemKeys");
        shipmentLoadsDischargeCreate.CollectionParameter<double>("Quantities");
        shipmentLoadsDischargeCreate.Parameter<string>("DischargeDate");
        shipmentLoadsDischargeCreate.Parameter<double>("Quantity");
        // ⚠️ .Optional() não é decoração: o ODataParameterReader RECUSA o payload que não traga
        // todo parâmetro não-opcional da assinatura. O caminho feliz da tela é registrar o ticket
        // SEM arquivo, então File/FileName/ContentType precisam poder faltar. TicketNumber e
        // Comments também: quem cobra o ticket é ShipmentLoadDischargeRules, com mensagem de
        // negócio em pt-BR — melhor que um 400 do reader que não nomeia o campo.
        // Precedente no próprio arquivo: shipmentLoadsRefuse.Parameter("DestinationWarehouseCode").
        shipmentLoadsDischargeCreate.Parameter<string>("TicketNumber").Optional();
        shipmentLoadsDischargeCreate.Parameter<string>("Comments").Optional();
        shipmentLoadsDischargeCreate.Parameter<string>("File").Optional();
        shipmentLoadsDischargeCreate.Parameter<string>("FileName").Optional();
        shipmentLoadsDischargeCreate.Parameter<string>("ContentType").Optional();
        shipmentLoadsDischargeCreate.Returns<IActionResult>();

        // O rateio inteiro viaja de novo e substitui o gravado (GAC-1171, rateio).
        var shipmentLoadsDischargeUpdate = modelBuilder.Action("ShipmentLoadsDischargeUpdate");
        shipmentLoadsDischargeUpdate.Parameter<Guid>("Key");
        shipmentLoadsDischargeUpdate.CollectionParameter<Guid>("SalesInvoiceItemKeys");
        shipmentLoadsDischargeUpdate.CollectionParameter<double>("Quantities");
        // DischargeDate segue OBRIGATÓRIA aqui: o serviço a grava sem condição, então deixá-la
        // faltar carimbaria hoje por cima da data já registrada.
        shipmentLoadsDischargeUpdate.Parameter<string>("DischargeDate");
        shipmentLoadsDischargeUpdate.Parameter<double>("Quantity");
        shipmentLoadsDischargeUpdate.Parameter<string>("TicketNumber").Optional();
        shipmentLoadsDischargeUpdate.Parameter<string>("Comments").Optional();
        shipmentLoadsDischargeUpdate.Returns<IActionResult>();

        var shipmentLoadsDischargeDelete = modelBuilder.Action("ShipmentLoadsDischargeDelete");
        shipmentLoadsDischargeDelete.Parameter<Guid>("Key");
        shipmentLoadsDischargeDelete.Returns<IActionResult>();

        // Transbordo da carga (GAC-1181): descarregar num armazém intermediário e recarregar,
        // sem que a viagem vire duas cargas. Três actions — iniciar, registrar a entrada e
        // estornar — mais o parâmetro TransshipmentKey de ShipmentLoadsAttachTransactions acima,
        // que fecha o ciclo vinculando a saída do transbordo.
        //
        // ⚠️ Quantidade em Edm.Double, NUNCA Edm.Decimal, e data em string — mesmas razões das
        // demais actions deste arquivo. Não existe parâmetro de tara: o romaneio só tem
        // GrossWeight/NetWeight, e a entrada do transbordo tem um peso único.
        var transshipmentStart = modelBuilder.Action("ShipmentLoadsTransshipmentStart");
        transshipmentStart.Parameter<Guid>("LoadKey");
        transshipmentStart.Parameter<string>("WarehouseCode");
        transshipmentStart.Parameter<string>("TransshipmentDate");
        transshipmentStart.Parameter<string>("Comments").Optional();
        // GAC-1176: "Transshipment" (padrão, quando omitido) | "Transfer". String e não enum,
        // como o Destination da recusa: enum em parâmetro de action exige o nome qualificado.
        transshipmentStart.Parameter<string>("Type").Optional();
        transshipmentStart.Returns<IActionResult>();

        // GAC-1176 — transferência entre armazéns de terceiros: a carga termina no armazém do
        // transbordo e encerra sem faturamento. Key é a chave do TRANSBORDO, não da carga.
        var transferComplete = modelBuilder.Action("ShipmentLoadsTransferComplete");
        transferComplete.Parameter<Guid>("Key");
        transferComplete.Returns<IActionResult>();

        var transferReopen = modelBuilder.Action("ShipmentLoadsTransferReopen");
        transferReopen.Parameter<Guid>("Key");
        transferReopen.Returns<IActionResult>();

        // GrossWeight e ReceiptStorageTransactionKey são opcionais: armazém próprio deriva o
        // peso do romaneio de Entrada em Armazenagem apontado por ReceiptStorageTransactionKey
        // (aí ele é obrigatório), e armazém de terceiro pesa o caminhão e informa GrossWeight
        // (aí não há romaneio prévio a apontar) — ShipmentLoadsTransshipmentRegisterEntryService
        // decide qual dos dois vale, pelo IsOwn do complemento do armazém.
        var transshipmentEntry = modelBuilder.Action("ShipmentLoadsTransshipmentRegisterEntry");
        transshipmentEntry.Parameter<Guid>("Key");
        transshipmentEntry.Parameter<string>("EntryDate");
        transshipmentEntry.Parameter<double>("GrossWeight").Optional();
        transshipmentEntry.Parameter<Guid?>("ReceiptStorageTransactionKey").Optional();
        transshipmentEntry.Returns<IActionResult>();

        var transshipmentReverse = modelBuilder.Action("ShipmentLoadsTransshipmentReverse");
        transshipmentReverse.Parameter<Guid>("Key");
        transshipmentReverse.Parameter<string>("Reason").Optional();
        transshipmentReverse.Returns<IActionResult>();

        // GAC-1181 fase 2 (redesenho): a action "ShipmentLoadsTransshipmentAttachLotExit" (Task 8)
        // saiu daqui — o botão "Vincular Saída do Lote" sai da tela numa task irmã. O SERVIÇO
        // (ShipmentLoadsTransshipmentAttachLotExitService) permanece: quem passa a chamá-lo é a
        // confirmação do romaneio de saída na pesagem (WeighingTicketsCompletedService), não mais
        // um ponto de entrada HTTP.

        // AttachmentType como STRING e não enum, como todo enum em parâmetro de action neste EDM.
        var shipmentLoadsAttachmentUpload = modelBuilder.Action("ShipmentLoadsAttachmentUpload");
        shipmentLoadsAttachmentUpload.Parameter<Guid>("LoadKey");
        // Description e File seguem obrigatórios porque o controller os exige explicitamente.
        // Os outros três têm default no controller — default que só serve para alguma coisa se o
        // payload puder omiti-los ("Outro" / "anexo" / "application/octet-stream").
        shipmentLoadsAttachmentUpload.Parameter<string>("Description");
        shipmentLoadsAttachmentUpload.Parameter<string>("File");
        shipmentLoadsAttachmentUpload.Parameter<string>("AttachmentType").Optional();
        shipmentLoadsAttachmentUpload.Parameter<string>("FileName").Optional();
        shipmentLoadsAttachmentUpload.Parameter<string>("ContentType").Optional();
        shipmentLoadsAttachmentUpload.Returns<IActionResult>();

        var shipmentLoadsAttachmentDelete = modelBuilder.Action("ShipmentLoadsAttachmentDelete");
        shipmentLoadsAttachmentDelete.Parameter<Guid>("Key");
        shipmentLoadsAttachmentDelete.Returns<IActionResult>();

        var shipmentLoadsAttachmentsList = modelBuilder.Function("ShipmentLoadsAttachmentsList");
        shipmentLoadsAttachmentsList.Parameter<Guid>("LoadKey");
        shipmentLoadsAttachmentsList.Returns<IActionResult>();

        var shipmentLoadsAttachmentsDownload = modelBuilder.Function("ShipmentLoadsAttachmentsDownload");
        shipmentLoadsAttachmentsDownload.Parameter<Guid>("Key");
        shipmentLoadsAttachmentsDownload.Returns<IActionResult>();

        var shipmentLoadsGetRefusableDocuments = modelBuilder.Function("ShipmentLoadsGetRefusableDocuments");
        shipmentLoadsGetRefusableDocuments.Parameter<Guid>("Key");
        shipmentLoadsGetRefusableDocuments.ReturnsCollection<ShipmentLoadRefusableDocumentDto>();

        var shipmentLoadsGetLinkableSapInvoices = modelBuilder.Function("ShipmentLoadsGetLinkableSapInvoices");
        shipmentLoadsGetLinkableSapInvoices.Parameter<Guid>("Key");
        shipmentLoadsGetLinkableSapInvoices.Parameter<string>("DateFrom");
        shipmentLoadsGetLinkableSapInvoices.Parameter<string>("DateTo");
        shipmentLoadsGetLinkableSapInvoices.ReturnsCollection<SapLinkableInvoiceDto>();

        // GAC-1226: prévia do vínculo (tipo e alerta de divergência). SapDocEntries = DocEntry separados por vírgula.
        var shipmentLoadsGetSapLinkPreview = modelBuilder.Function("ShipmentLoadsGetSapLinkPreview");
        shipmentLoadsGetSapLinkPreview.Parameter<Guid>("Key");
        shipmentLoadsGetSapLinkPreview.Parameter<Guid>("SalesShipmentReleaseKey");
        shipmentLoadsGetSapLinkPreview.Parameter<string>("SapDocEntries");
        shipmentLoadsGetSapLinkPreview.Returns<SapLinkPreviewDto>();

        var shipmentLoadsGetPendingRefusal = modelBuilder.Function("ShipmentLoadsGetPendingRefusal");
        shipmentLoadsGetPendingRefusal.Parameter<Guid>("Key");
        shipmentLoadsGetPendingRefusal.ReturnsCollection<ShipmentLoadPendingRefusalReturnDto>();

        // GAC-1226 §7.1: liberações planejadas da carga para a NF antecipada; vazia com a emissão antecipada desligada.
        var shipmentLoadsGetAdvanceReleases = modelBuilder.Function("ShipmentLoadsGetAdvanceReleases");
        shipmentLoadsGetAdvanceReleases.Parameter<Guid>("Key");
        shipmentLoadsGetAdvanceReleases.ReturnsCollection<SalesShipmentReleaseAvailableDto>();

        var shipmentLoadsGetPurchaseLegs = modelBuilder.Function("ShipmentLoadsGetPurchaseLegs");
        shipmentLoadsGetPurchaseLegs.Parameter<Guid>("Key");
        shipmentLoadsGetPurchaseLegs.ReturnsCollection<ShipmentLoadPurchaseLegDto>();

        var salesShipmentReleasesCancelation = modelBuilder.Action("SalesShipmentReleasesCancelation");
        salesShipmentReleasesCancelation.Parameter<Guid>("Key");
        salesShipmentReleasesCancelation.Parameter<string>("CancellationReason");
        salesShipmentReleasesCancelation.Returns<IActionResult>();

        var salesShipmentReleasesPause = modelBuilder.Action("SalesShipmentReleasesPause");
        salesShipmentReleasesPause.Parameter<Guid>("Key");
        salesShipmentReleasesPause.Returns<IActionResult>();

        var salesShipmentReleasesRecalculateBalance = modelBuilder.Action("SalesShipmentReleasesRecalculateBalance");
        salesShipmentReleasesRecalculateBalance.Parameter<Guid>("Key");
        salesShipmentReleasesRecalculateBalance.Returns<SalesShipmentReleaseRecalcResultDto>();

        var salesShipmentReleasesRecalculateAllBalances = modelBuilder.Action("SalesShipmentReleasesRecalculateAllBalances");
        salesShipmentReleasesRecalculateAllBalances.Returns<SalesShipmentReleaseRecalcAllResultDto>();

        var salesShipmentReleasesBackfillDeliveryLocationName = modelBuilder.Action("SalesShipmentReleasesBackfillDeliveryLocationName");
        salesShipmentReleasesBackfillDeliveryLocationName.Returns<SalesShipmentReleaseBackfillResultDto>();

        var salesShipmentReleasesClose = modelBuilder.Action("SalesShipmentReleasesClose");
        salesShipmentReleasesClose.Parameter<Guid>("Key");
        salesShipmentReleasesClose.Returns<IActionResult>();

        var salesShipmentReleasesReopen = modelBuilder.Action("SalesShipmentReleasesReopen");
        salesShipmentReleasesReopen.Parameter<Guid>("Key");
        salesShipmentReleasesReopen.Returns<IActionResult>();

        var salesShipmentReleasesGetAvailable = modelBuilder.Function("SalesShipmentReleasesGetAvailable");
        salesShipmentReleasesGetAvailable.Parameter<string>("ItemCode");
        // Escape do filtro de saldo do contrato. NAO existe guard de saldo no faturamento
        // (decisao de 21/08/2026, ancorada no <remarks> de ShipmentBillingCreateSalesInvoiceService):
        // este parametro so muda o que a lista MOSTRA, nunca o que o servico aceita. Opcional para
        // a rota de um parametro so continuar valida.
        salesShipmentReleasesGetAvailable.Parameter<bool>("IncludeContractsWithoutBalance").Optional();
        salesShipmentReleasesGetAvailable.Returns<ICollection<SalesShipmentReleaseAvailableDto>>();

        var salesContractsClose = modelBuilder.Action("SalesContractsClose");
        salesContractsClose.Parameter<Guid>("Key");
        salesContractsClose.Returns<IActionResult>();

        // Espelho de PurchaseContractsSetSignatureStatus — ver o comentário lá.
        var salesContractsSetSignatureStatus = modelBuilder.Action("SalesContractsSetSignatureStatus");
        salesContractsSetSignatureStatus.Parameter<Guid>("Key");
        salesContractsSetSignatureStatus.Parameter<string>("SignatureStatus").Nullable = true;
        salesContractsSetSignatureStatus.Returns<IActionResult>();

        var salesContractsReopen = modelBuilder.Action("SalesContractsReopen");
        salesContractsReopen.Parameter<Guid>("Key");
        salesContractsReopen.Returns<IActionResult>();

        var salesContractsGetShipmentReleasesAvailable = modelBuilder.Function("SalesContractsGetShipmentReleasesAvailable");
        salesContractsGetShipmentReleasesAvailable.Returns<SalesContract>();

        var salesContractsCreateReallocation = modelBuilder.Action("SalesContractsCreateReallocation");
        salesContractsCreateReallocation.Parameter<Guid>("SalesInvoiceItemKey");
        salesContractsCreateReallocation.Parameter<Guid>("SourceSalesContractKey");
        salesContractsCreateReallocation.Parameter<Guid>("TargetSalesContractKey");
        // Nulo = o servidor escolhe a liberação do destino por FIFO (data de liberação).
        salesContractsCreateReallocation.Parameter<Guid?>("TargetSalesShipmentReleaseKey");
        salesContractsCreateReallocation.Parameter<decimal>("Volume");
        // Opt-in explícito para o saldo do destino ficar negativo; exige Reason.
        salesContractsCreateReallocation.Parameter<bool>("AllowNegativeBalance");
        salesContractsCreateReallocation.Parameter<string>("Reason");
        salesContractsCreateReallocation.Returns<IActionResult>();

        var salesContractsGetReconciliationTargets = modelBuilder.Function("SalesContractsGetReconciliationTargets");
        salesContractsGetReconciliationTargets.Parameter<Guid>("SalesInvoiceItemKey");
        salesContractsGetReconciliationTargets.Parameter<Guid>("SourceSalesContractKey");
        salesContractsGetReconciliationTargets.Parameter<bool>("IncludeOtherCustomers");
        salesContractsGetReconciliationTargets.Returns<ICollection<SalesContractReconciliationTargetDto>>();

        var salesContractsGetNegativeBalances = modelBuilder.Function("SalesContractsGetNegativeBalances");
        salesContractsGetNegativeBalances.Returns<ICollection<SalesContractNegativeBalanceDto>>();

        var salesContractsDeleteReallocation = modelBuilder.Action("SalesContractsDeleteReallocation");
        salesContractsDeleteReallocation.Parameter<Guid>("Key");
        salesContractsDeleteReallocation.Returns<IActionResult>();

        var salesContractsRecalculateBalance = modelBuilder.Action("SalesContractsRecalculateBalance");
        salesContractsRecalculateBalance.Parameter<Guid>("Key");
        salesContractsRecalculateBalance.Returns<SalesContractRecalcResultDto>();

        var salesContractsRecalculateAllBalances = modelBuilder.Action("SalesContractsRecalculateAllBalances");
        salesContractsRecalculateAllBalances.Returns<SalesContractRecalcAllResultDto>();

        // Fixação de preço de contrato de venda: criação/exclusão como actions (o frontend
        // invoca pelo ODataModel e a linha aparece/some sem recarregar a rota) e o ciclo de
        // aprovação da diretoria. Espelha as actions de PurchaseContractsPriceFixation*.
        var salesPriceFixationCreate = modelBuilder.Action("SalesContractsPriceFixationCreate");
        salesPriceFixationCreate.Parameter<Guid>("SalesContractKey");
        salesPriceFixationCreate.EntityParameter<SalesContractPriceFixation>("Fixation");
        salesPriceFixationCreate.Returns<IActionResult>();

        // Key é a chave da FIXAÇÃO, não a do contrato.
        var salesPriceFixationDelete = modelBuilder.Action("SalesContractsPriceFixationDelete");
        salesPriceFixationDelete.Parameter<Guid>("Key");
        salesPriceFixationDelete.Returns<IActionResult>();

        var salesPriceFixationApproval = modelBuilder.Action("SalesContractsPriceFixationApproval");
        salesPriceFixationApproval.Parameter<Guid>("Key");
        salesPriceFixationApproval.Parameter<string>("Comments");
        salesPriceFixationApproval.Returns<IActionResult>();

        var salesPriceFixationReject = modelBuilder.Action("SalesContractsPriceFixationReject");
        salesPriceFixationReject.Parameter<Guid>("Key");
        salesPriceFixationReject.Parameter<string>("Comments");
        salesPriceFixationReject.Returns<IActionResult>();

        var salesPriceFixationCancel = modelBuilder.Action("SalesContractsPriceFixationCancel");
        salesPriceFixationCancel.Parameter<Guid>("Key");
        salesPriceFixationCancel.Returns<IActionResult>();

        // Washout do contrato de venda (spec 2026-10-15). A criação recebe a entidade inteira; nas demais, Key é a
        // chave do WASHOUT, não a do contrato.
        var salesWashoutCreate = modelBuilder.Action("SalesContractsWashoutCreate");
        salesWashoutCreate.Parameter<Guid>("SalesContractKey");
        salesWashoutCreate.EntityParameter<SalesContractWashout>("Washout");
        salesWashoutCreate.Returns<IActionResult>();

        var salesWashoutApproval = modelBuilder.Action("SalesContractsWashoutApproval");
        salesWashoutApproval.Parameter<Guid>("Key");
        salesWashoutApproval.Parameter<string>("Comments").Nullable = true;
        salesWashoutApproval.Returns<IActionResult>();

        var salesWashoutReject = modelBuilder.Action("SalesContractsWashoutReject");
        salesWashoutReject.Parameter<Guid>("Key");
        salesWashoutReject.Parameter<string>("Comments").Nullable = true;
        salesWashoutReject.Returns<IActionResult>();

        var salesWashoutReverse = modelBuilder.Action("SalesContractsWashoutReverse");
        salesWashoutReverse.Parameter<Guid>("Key");
        salesWashoutReverse.Parameter<string>("Reason").Nullable = true;
        salesWashoutReverse.Returns<IActionResult>();

        // Comentários do contrato (compra e venda). Tudo por action, e não POST/PATCH na coleção
        // aninhada, por dois motivos: a mutação e a linha do log de alterações entram no mesmo
        // SaveChanges de um service único, e o Detail do frontend não tem o "Salvar" da tela — o
        // update group é diferido, e uma escrita pendente ali derrubaria o batch inteiro.
        var purchaseContractsCommentCreate = modelBuilder.Action("PurchaseContractsCommentCreate");
        purchaseContractsCommentCreate.Parameter<Guid>("ContractKey");
        purchaseContractsCommentCreate.Parameter<string>("Text");
        purchaseContractsCommentCreate.Returns<IActionResult>();

        // Key é a chave do COMENTÁRIO, não a do contrato.
        var purchaseContractsCommentUpdate = modelBuilder.Action("PurchaseContractsCommentUpdate");
        purchaseContractsCommentUpdate.Parameter<Guid>("Key");
        purchaseContractsCommentUpdate.Parameter<string>("Text");
        purchaseContractsCommentUpdate.Returns<IActionResult>();

        var purchaseContractsCommentDelete = modelBuilder.Action("PurchaseContractsCommentDelete");
        purchaseContractsCommentDelete.Parameter<Guid>("Key");
        purchaseContractsCommentDelete.Returns<IActionResult>();

        var salesContractsCommentCreate = modelBuilder.Action("SalesContractsCommentCreate");
        salesContractsCommentCreate.Parameter<Guid>("ContractKey");
        salesContractsCommentCreate.Parameter<string>("Text");
        salesContractsCommentCreate.Returns<IActionResult>();

        var salesContractsCommentUpdate = modelBuilder.Action("SalesContractsCommentUpdate");
        salesContractsCommentUpdate.Parameter<Guid>("Key");
        salesContractsCommentUpdate.Parameter<string>("Text");
        salesContractsCommentUpdate.Returns<IActionResult>();

        var salesContractsCommentDelete = modelBuilder.Action("SalesContractsCommentDelete");
        salesContractsCommentDelete.Parameter<Guid>("Key");
        salesContractsCommentDelete.Returns<IActionResult>();

        var shipmentBillingCreateSalesInvoice =
            modelBuilder.Action("ShipmentBillingCreateSalesInvoice");
        shipmentBillingCreateSalesInvoice.EntityParameter<SalesInvoice>("SalesInvoice");
        shipmentBillingCreateSalesInvoice.Returns<IActionResult>();
        
        // Era ShipmentBillingDeleteInvoice. Renomeada junto com o serviço: o estorno desfaz a
        // EXPEDIÇÃO, não o faturamento, e saiu da tela de faturamento para a Montagem de Carga.
        var shippingTransactionsReverse = modelBuilder.Action("ShippingTransactionsReverse");
        shippingTransactionsReverse.Parameter<Guid>("Key");
        shippingTransactionsReverse.Returns<IActionResult>();

        var shippingTransactionsChangeRelease = modelBuilder.Action("ShippingTransactionsChangeRelease");
        shippingTransactionsChangeRelease.CollectionParameter<Guid>("SalesStorageTransactionKeys");
        shippingTransactionsChangeRelease.CollectionParameter<Guid>("TargetShipmentReleaseKeys");
        shippingTransactionsChangeRelease.Parameter<string>("Reason");
        shippingTransactionsChangeRelease.Returns<IActionResult>();

        var salesInvoicesCancel = modelBuilder.Action("SalesInvoicesCancel");
        salesInvoicesCancel.Parameter<Guid>("Key");
        salesInvoicesCancel.Returns<IActionResult>();
        
        // Retorno de documento de saída LEGADO. A escolha do que volta é por ROMANEIO — cada um é
        // uma carreta —, e Quantities é um array PARALELO a StorageTransactionKeys com quanto
        // voltou de cada uma. Omitido, cada romaneio volta inteiro: é o contrato anterior, e o
        // único que o destino "segue viagem" aceita.
        // ⚠️ double, e não decimal: o UI5 serializa Edm.Decimal como string e o backend devolve
        // um 400 que não nomeia o campo. Destination vai como STRING, e não como enum, pelo mesmo
        // motivo da recusa de carga.
        var salesInvoicesReturn = modelBuilder.Action("SalesInvoicesReturn");
        salesInvoicesReturn.Parameter<Guid>("Key");
        salesInvoicesReturn.CollectionParameter<Guid>("StorageTransactionKeys");
        salesInvoicesReturn.CollectionParameter<double>("Quantities").Optional();
        salesInvoicesReturn.Parameter<string>("Destination");
        salesInvoicesReturn.Parameter<string>("DestinationWarehouseCode").Optional();
        salesInvoicesReturn.Parameter<string>("Reason");
        salesInvoicesReturn.Returns<IActionResult>();

        var salesInvoicesGetReturnableShipments =
            modelBuilder.Function("SalesInvoicesGetReturnableShipments");
        salesInvoicesGetReturnableShipments.Parameter<Guid>("Key");
        salesInvoicesGetReturnableShipments.ReturnsCollection<SalesInvoiceReturnableShipmentDto>();
        
        // Regra de ativação da tributação da NF-e STANDALONE, para a tela travar a linha.
        var taxCalculationIsActive = modelBuilder.Function("TaxCalculationIsActive");
        taxCalculationIsActive.Parameter<string>("BranchCode");
        taxCalculationIsActive.Returns<bool>();

        // Emissão de NF-e pelo fluxo do Siagro (vale também em SAPB1; difere do portão de tributos).
        var nfeIssuanceIsActive = modelBuilder.Function("NfeIssuanceIsActive");
        nfeIssuanceIsActive.Parameter<string>("BranchCode");
        nfeIssuanceIsActive.Returns<bool>();

        // Listas do SAP para a filial (sequência de NF e depósito); só SAPB1.
        modelBuilder.ComplexType<SiagroB1.Domain.Dtos.Sap.SapOptionDto>();
        // Condições de pagamento para o complemento fiscal, nos dois modos (local ou OCTG do SAP).
        modelBuilder.Function("PaymentConditionOptions").ReturnsCollection<SiagroB1.Domain.Dtos.Sap.SapOptionDto>();
        modelBuilder.ComplexType<SiagroB1.Domain.Dtos.Sap.SapWithholdingOptionDto>();
        modelBuilder.Function("SapSupplierGroups").ReturnsCollection<SiagroB1.Domain.Dtos.Sap.SapOptionDto>();
        modelBuilder.Function("SapWithholdingCodes").ReturnsCollection<SiagroB1.Domain.Dtos.Sap.SapWithholdingOptionDto>();
        modelBuilder.Function("SapNfSequences").ReturnsCollection<SiagroB1.Domain.Dtos.Sap.SapOptionDto>();
        var sapNfSequencesOfBranch = modelBuilder.Function("SapNfSequencesOfBranch");
        sapNfSequencesOfBranch.Parameter<string>("BranchCode");
        sapNfSequencesOfBranch.ReturnsCollection<SiagroB1.Domain.Dtos.Sap.SapOptionDto>();
        var sapWarehouses = modelBuilder.Function("SapWarehouses");
        sapWarehouses.Parameter<string>("BranchCode");
        sapWarehouses.ReturnsCollection<SiagroB1.Domain.Dtos.Sap.SapOptionDto>();

        // Último erro do SAP no documento de saída (faixa da tela; vazio em STANDALONE). GAC-1226 parte B.
        var salesInvoicesSapLastError = modelBuilder.Function("SalesInvoicesSapLastError");
        salesInvoicesSapLastError.Parameter<Guid>("Key");
        salesInvoicesSapLastError.Returns<string>();

        // Último erro do SAP no Documento de Entrada (faixa da tela; vazio em STANDALONE). GAC-1226 fatia 3.
        var purchaseInvoicesSapLastError = modelBuilder.Function("PurchaseInvoicesSapLastError");
        purchaseInvoicesSapLastError.Parameter<Guid>("Key");
        purchaseInvoicesSapLastError.Returns<string>();

        // Prévia do CFOP para a tela; a gravação continua sendo do serviço de criação.
        var salesInvoicesResolveCfop = modelBuilder.Function("SalesInvoicesResolveCfop");
        salesInvoicesResolveCfop.Parameter<int>("UsageCode");
        salesInvoicesResolveCfop.Parameter<string>("BranchCode");
        salesInvoicesResolveCfop.Parameter<string>("CardCode");
        salesInvoicesResolveCfop.Returns<string>();

        var salesInvoicesConfirm = modelBuilder.Action("SalesInvoicesConfirm");
        salesInvoicesConfirm.Parameter<Guid>("Key");
        salesInvoicesConfirm.Returns<IActionResult>();
        
        var salesInvoicesReverseConfirm = modelBuilder.Action("SalesInvoicesReverseConfirm");
        salesInvoicesReverseConfirm.Parameter<Guid>("Key");
        salesInvoicesReverseConfirm.Returns<IActionResult>();
        
        var salesInvoicesSetDocumentNumber = modelBuilder.Action("SalesInvoicesSetDocumentNumber");
        salesInvoicesSetDocumentNumber.Parameter<Guid>("Key");
        salesInvoicesSetDocumentNumber.Parameter<string>("DocumentNumber");
        salesInvoicesSetDocumentNumber.Parameter<string>("DocumentSeries");
        salesInvoicesSetDocumentNumber.Parameter<string>("ChaveNFe");
        salesInvoicesSetDocumentNumber.Parameter<bool>("WithoutTaxDocument");
        salesInvoicesSetDocumentNumber.Returns<IActionResult>();

        var salesInvoicesCommentCreate = modelBuilder.Action("SalesInvoicesCommentCreate");
        salesInvoicesCommentCreate.Parameter<Guid>("InvoiceKey");
        salesInvoicesCommentCreate.Parameter<string>("Text");
        salesInvoicesCommentCreate.Returns<IActionResult>();

        var salesInvoicesCommentUpdate = modelBuilder.Action("SalesInvoicesCommentUpdate");
        salesInvoicesCommentUpdate.Parameter<Guid>("Key");
        salesInvoicesCommentUpdate.Parameter<string>("Text");
        salesInvoicesCommentUpdate.Returns<IActionResult>();

        var salesInvoicesCommentDelete = modelBuilder.Action("SalesInvoicesCommentDelete");
        salesInvoicesCommentDelete.Parameter<Guid>("Key");
        salesInvoicesCommentDelete.Returns<IActionResult>();


        var weighingTicketsFirstWeighing = modelBuilder.Action("WeighingTicketsFirstWeighing");
        weighingTicketsFirstWeighing.Parameter<Guid>("Key");
        weighingTicketsFirstWeighing.Parameter<int>("Value");
        weighingTicketsFirstWeighing.Parameter<string>("Comments");
        weighingTicketsFirstWeighing.Parameter<string>("CaptureId");
        weighingTicketsFirstWeighing.Parameter<string>("ScaleCode");
        weighingTicketsFirstWeighing.Returns<IActionResult>();
        
        var weighingTicketsSecondWeighing = modelBuilder.Action("WeighingTicketsSecondWeighing");
        weighingTicketsSecondWeighing.Parameter<Guid>("Key");
        weighingTicketsSecondWeighing.Parameter<int>("Value");
        weighingTicketsSecondWeighing.Parameter<string>("Comments");
        weighingTicketsSecondWeighing.Parameter<string>("CaptureId");
        weighingTicketsSecondWeighing.Parameter<string>("ScaleCode");
        weighingTicketsSecondWeighing.Returns<IActionResult>();

        var weighingTicketsCompleted = modelBuilder.Action("WeighingTicketsCompleted");
        weighingTicketsCompleted.Parameter<Guid>("Key");
        weighingTicketsCompleted.Returns<IActionResult>();
        
        var weighingTicketsCancel = modelBuilder.Action("WeighingTicketsCancel");
        weighingTicketsCancel.Parameter<Guid>("Key");
        weighingTicketsCancel.Returns<IActionResult>();
        
        var weighingTicketsReOpen = modelBuilder.Action("WeighingTicketsReOpen");
        weighingTicketsReOpen.Parameter<Guid>("Key");
        weighingTicketsReOpen.Returns<IActionResult>();
        
        var ownershipTransfersConfirm = modelBuilder.Action("OwnershipTransfersConfirm");
        ownershipTransfersConfirm.Parameter<Guid>("Key");
        ownershipTransfersConfirm.Returns<IActionResult>();

        var ownershipTransfersCancel = modelBuilder.Action("OwnershipTransfersCancel");
        ownershipTransfersCancel.Parameter<Guid>("Key");   
        ownershipTransfersCancel.Returns<IActionResult>();
        
        var ownershipTransfersListStorageAddressesBalanceByProduct =
            modelBuilder.Function("OwnershipTransfersListStorageAddressesBalanceByProduct");
        ownershipTransfersListStorageAddressesBalanceByProduct.Parameter<string>("ItemCode");
        ownershipTransfersListStorageAddressesBalanceByProduct.Parameter<string>("IgnoreCode");
        ownershipTransfersListStorageAddressesBalanceByProduct.Returns<IActionResult>();

        // Conferência de Saldo de Armazém (GAC-1164)
        var warehouseReconciliationsSendApproval = modelBuilder.Action("WarehouseReconciliationsSendApproval");
        warehouseReconciliationsSendApproval.Parameter<Guid>("Key");
        warehouseReconciliationsSendApproval.Returns<IActionResult>();

        var warehouseReconciliationsWithdrawApproval = modelBuilder.Action("WarehouseReconciliationsWithdrawApproval");
        warehouseReconciliationsWithdrawApproval.Parameter<Guid>("Key");
        warehouseReconciliationsWithdrawApproval.Returns<IActionResult>();

        var warehouseReconciliationsApproval = modelBuilder.Action("WarehouseReconciliationsApproval");
        warehouseReconciliationsApproval.Parameter<Guid>("Key");
        warehouseReconciliationsApproval.Parameter<string>("Comments");
        warehouseReconciliationsApproval.Returns<IActionResult>();

        var warehouseReconciliationsReject = modelBuilder.Action("WarehouseReconciliationsReject");
        warehouseReconciliationsReject.Parameter<Guid>("Key");
        warehouseReconciliationsReject.Parameter<string>("Comments");
        warehouseReconciliationsReject.Returns<IActionResult>();

        var warehouseReconciliationsCancel = modelBuilder.Action("WarehouseReconciliationsCancel");
        warehouseReconciliationsCancel.Parameter<Guid>("Key");
        warehouseReconciliationsCancel.Parameter<string>("Reason");
        warehouseReconciliationsCancel.Returns<IActionResult>();

        // Distribuição da perda entre liberações (GAC-1164 §9). Duas coleções paralelas, mesmo padrão
        // PROVADO de ShipmentLoadsRefuse (Guid + double).
        var warehouseReconciliationsDistributeLoss = modelBuilder.Action("WarehouseReconciliationsDistributeLoss");
        warehouseReconciliationsDistributeLoss.Parameter<Guid>("Key");
        warehouseReconciliationsDistributeLoss.CollectionParameter<Guid>("ShipmentReleaseKeys");
        warehouseReconciliationsDistributeLoss.CollectionParameter<double>("Quantities");
        warehouseReconciliationsDistributeLoss.Returns<IActionResult>();

        var warehouseReconciliationsAttachmentUpload = modelBuilder.Action("WarehouseReconciliationsAttachmentUpload");
        warehouseReconciliationsAttachmentUpload.Parameter<Guid>("ReconciliationKey");
        warehouseReconciliationsAttachmentUpload.Parameter<string>("Description");
        warehouseReconciliationsAttachmentUpload.Parameter<string>("File");
        warehouseReconciliationsAttachmentUpload.Parameter<string>("FileName");
        warehouseReconciliationsAttachmentUpload.Parameter<string>("ContentType");
        warehouseReconciliationsAttachmentUpload.Returns<IActionResult>();

        var warehouseReconciliationsGetBalancePreview = modelBuilder.Function("WarehouseReconciliationsGetBalancePreview");
        warehouseReconciliationsGetBalancePreview.Parameter<string>("WarehouseCode");
        warehouseReconciliationsGetBalancePreview.Parameter<string>("ItemCode");
        warehouseReconciliationsGetBalancePreview.Parameter<string>("ReferenceDate");
        warehouseReconciliationsGetBalancePreview.Returns<IActionResult>();

        var warehouseReconciliationsAttachmentsList = modelBuilder.Function("WarehouseReconciliationsAttachmentsList");
        warehouseReconciliationsAttachmentsList.Parameter<Guid>("ReconciliationKey");
        warehouseReconciliationsAttachmentsList.Returns<IActionResult>();

        var warehouseReconciliationsAttachmentsDownload = modelBuilder.Function("WarehouseReconciliationsAttachmentsDownload");
        warehouseReconciliationsAttachmentsDownload.Parameter<Guid>("Key");
        warehouseReconciliationsAttachmentsDownload.Returns<IActionResult>();

        // Linhas gravadas da distribuição da perda, para as telas de detalhe e aprovação (GAC-1164 §9.9).
        var warehouseReconciliationsListReleases = modelBuilder.Function("WarehouseReconciliationsListReleases");
        warehouseReconciliationsListReleases.Parameter<Guid>("Key");
        warehouseReconciliationsListReleases.Returns<IActionResult>();

        // Romaneios de quebra/sobra de descarga (16/17) no período — tela "Ajustes de Descarga" (troca nota).
        var purchaseDischargesList = modelBuilder.Function("PurchaseDischargesList");
        purchaseDischargesList.Parameter<string>("DateFrom");
        purchaseDischargesList.Parameter<string>("DateTo");
        purchaseDischargesList.Returns<IActionResult>();

        // Conciliação Fiscal de Compras (spec 2026-10-13): NF do fornecedor × romaneio de compra.
        var fiscalTransactions = modelBuilder.Function("PurchaseFiscalReconciliationTransactions");
        fiscalTransactions.Parameter<string>("CardCode");
        fiscalTransactions.Parameter<string>("ItemCode");
        fiscalTransactions.Parameter<string>("ContractCode");
        fiscalTransactions.Parameter<string>("DateFrom");
        fiscalTransactions.Parameter<string>("DateTo");
        fiscalTransactions.Returns<IActionResult>();

        var fiscalInvoiceLines = modelBuilder.Function("PurchaseFiscalReconciliationInvoiceLines");
        fiscalInvoiceLines.Parameter<string>("CardCode");
        fiscalInvoiceLines.Parameter<string>("ItemCode");
        fiscalInvoiceLines.Parameter<string>("ContractCode");
        fiscalInvoiceLines.Parameter<string>("DateFrom");
        fiscalInvoiceLines.Parameter<string>("DateTo");
        fiscalInvoiceLines.Parameter<string>("IssuerCardCode");
        fiscalInvoiceLines.Parameter<bool>("IncludeFullyLinked");
        fiscalInvoiceLines.Returns<IActionResult>();

        var fiscalLinks = modelBuilder.Function("PurchaseFiscalReconciliationLinks");
        fiscalLinks.Parameter<Guid>("TransactionKey");
        fiscalLinks.Returns<IActionResult>();

        var fiscalSuggest = modelBuilder.Action("PurchaseFiscalReconciliationSuggest");
        fiscalSuggest.CollectionParameter<Guid>("InvoiceItemKeys");
        fiscalSuggest.CollectionParameter<Guid>("TransactionKeys");
        fiscalSuggest.ReturnsCollection<FiscalReconciliationPairDto>();

        var fiscalSave = modelBuilder.Action("PurchaseFiscalReconciliationSave");
        fiscalSave.CollectionParameter<Guid>("InvoiceItemKeys");
        fiscalSave.CollectionParameter<Guid>("TransactionKeys");
        fiscalSave.CollectionParameter<double>("Quantities");

        var fiscalRemove = modelBuilder.Action("PurchaseFiscalReconciliationRemove");
        fiscalRemove.Parameter<Guid>("Key");

        var fiscalConfirm = modelBuilder.Action("PurchaseFiscalReconciliationConfirm");
        fiscalConfirm.Parameter<Guid>("TransactionKey");

        var fiscalUnconfirm = modelBuilder.Action("PurchaseFiscalReconciliationUnconfirm");
        fiscalUnconfirm.Parameter<Guid>("TransactionKey");

        var storageInvoiceClosing = modelBuilder.Action("StorageInvoiceClosing");
        storageInvoiceClosing.Parameter<Guid>("DocNumberKey");
        storageInvoiceClosing.Parameter<string>("Code").Optional();
        storageInvoiceClosing.Parameter<string>("StorageAddressCode");
        storageInvoiceClosing.Parameter<DateTime>("PeriodStart");
        storageInvoiceClosing.Parameter<DateTime>("PeriodEnd");
        storageInvoiceClosing.Parameter<DateTime>("ClosingDate");
        storageInvoiceClosing.Parameter<string?>("Notes");
        storageInvoiceClosing.Parameter<bool>("IncludeUnpricedItems");
        storageInvoiceClosing.Returns<IActionResult>();
        
        // Spec 2026-10-19 parte 3: documentos de saída, títulos a receber e saldo a faturar da fatura.
        var storageInvoiceBilling = modelBuilder.Function("StorageInvoiceBilling");
        storageInvoiceBilling.Parameter<Guid>("Key");
        storageInvoiceBilling.Returns<StorageInvoiceBillingDto>();

        var storageInvoiceCancellation = modelBuilder.Action("StorageInvoiceCancellation");
        storageInvoiceCancellation.Parameter<Guid>("StorageInvoiceKey");
        storageInvoiceCancellation.Parameter<string>("Reason");
        storageInvoiceCancellation.Returns<IActionResult>();
        

        // Cadastro de conta financeira (caixa/banco). Sem saldo aqui — a posição de caixa é
        // derivada do ledger de baixas e só ganha tela na Fase 4.
        modelBuilder.EntitySet<FinancialAccount>("FinancialAccounts");

        modelBuilder.EntitySet<FinancialDocument>("FinancialDocuments");
        modelBuilder.EntitySet<FinancialSettlement>("FinancialSettlements");
        modelBuilder.EntitySet<FinancialDocumentChangeLog>("FinancialDocumentChangeLogs");
        modelBuilder.EntitySet<FinancialAccountEntry>("FinancialAccountEntries");
        modelBuilder.EntitySet<FinancialAccountTransfer>("FinancialAccountTransfers");
        modelBuilder.EntitySet<FinancialAccountReconciliation>("FinancialAccountReconciliations");

        // [NotMapped] some do EDM: sem estes AddProperty, $select=OpenAmount devolve 400 e a
        // tela não consegue mostrar o saldo.
        foreach (var property in new[]
                 {
                     nameof(FinancialDocument.OpenAmount),
                     nameof(FinancialDocument.IsBlockedForSettlement),
                     nameof(FinancialDocument.IsOverdue),
                     nameof(FinancialDocument.AvailableAdvanceAmount),
                     nameof(FinancialDocument.AvailableToSettleAmount)
                 })
        {
            modelBuilder.StructuralTypes.First(t => t.ClrType == typeof(FinancialDocument))
                .AddProperty(typeof(FinancialDocument).GetProperty(property));
        }

        // Baixa e estorno.
        // ⚠️ Edm.Double, NUNCA Edm.Decimal: o UI5 v4 serializa decimal como STRING e o backend
        // devolve 400 sem nomear o campo. Data e enum vão como string, pelo mesmo motivo.
        var financialSettle = modelBuilder.Action("FinancialDocumentsSettle");
        financialSettle.Parameter<Guid>("Key");
        financialSettle.Parameter<string>("FinancialAccountCode");
        financialSettle.Parameter<double>("Amount");
        financialSettle.Parameter<string>("SettlementDate");
        financialSettle.Parameter<double>("InterestAmount").Optional();
        financialSettle.Parameter<double>("FineAmount").Optional();
        financialSettle.Parameter<double>("DiscountAmount").Optional();
        financialSettle.Parameter<string>("DocumentReference").Optional();
        financialSettle.Parameter<string>("Notes").Optional();
        financialSettle.Returns<IActionResult>();

        // Lançamentos manuais e reconciliação de conta. Valores em Double: o OData recusa decimal vindo como string.
        var accountEntryCreate = modelBuilder.Action("FinancialAccountEntriesCreate");
        accountEntryCreate.Parameter<string>("FinancialAccountCode");
        accountEntryCreate.Parameter<string>("EntryDate");
        accountEntryCreate.Parameter<double>("Amount");
        accountEntryCreate.Parameter<string>("Description");
        accountEntryCreate.Parameter<string>("DocumentReference").Optional();
        accountEntryCreate.Parameter<string>("Notes").Optional();
        accountEntryCreate.Parameter<string>("CostCenterCode").Optional();
        accountEntryCreate.Parameter<string>("AccountingItemCode").Optional();
        accountEntryCreate.Parameter<string>("DistributionRuleCode").Optional();
        accountEntryCreate.Parameter<string>("LedgerAccountCode").Optional();
        accountEntryCreate.Returns<Guid>();

        var accountTransferCreate = modelBuilder.Action("FinancialAccountTransfersCreate");
        accountTransferCreate.Parameter<string>("FromAccountCode");
        accountTransferCreate.Parameter<string>("ToAccountCode");
        accountTransferCreate.Parameter<string>("TransferDate");
        accountTransferCreate.Parameter<double>("Amount");
        accountTransferCreate.Parameter<string>("Description").Optional();
        accountTransferCreate.Parameter<string>("Notes").Optional();
        accountTransferCreate.Returns<Guid>();

        var reconciliationOpen = modelBuilder.Action("FinancialAccountReconciliationsOpen");
        reconciliationOpen.Parameter<string>("FinancialAccountCode");
        reconciliationOpen.Parameter<string>("StatementDate");
        reconciliationOpen.Parameter<double>("StatementBalance");
        reconciliationOpen.Parameter<string>("Notes").Optional();
        reconciliationOpen.Returns<Guid>();

        var reconciliationSetLines = modelBuilder.Action("FinancialAccountReconciliationsSetLines");
        reconciliationSetLines.Parameter<Guid>("Key");
        reconciliationSetLines.CollectionParameter<Guid>("MarkSettlements").Optional();
        reconciliationSetLines.CollectionParameter<Guid>("MarkEntries").Optional();
        reconciliationSetLines.CollectionParameter<Guid>("UnmarkSettlements").Optional();
        reconciliationSetLines.CollectionParameter<Guid>("UnmarkEntries").Optional();
        reconciliationSetLines.Returns<IActionResult>();

        foreach (var name in new[] { "FinancialAccountReconciliationsClose", "FinancialAccountReconciliationsReopen",
                     "FinancialAccountReconciliationsDelete" })
        {
            var action = modelBuilder.Action(name);
            action.Parameter<Guid>("Key");
            action.Returns<IActionResult>();
        }

        var reconciliationLines = modelBuilder.Function("FinancialAccountReconciliationsGetLines");
        reconciliationLines.Parameter<Guid>("Key");
        reconciliationLines.Returns<FinancialAccountReconciliationLinesDto>();

        var accountMovements = modelBuilder.Function("FinancialAccountsGetMovements");
        accountMovements.Parameter<string>("AccountCode");
        accountMovements.Parameter<string>("DateFrom");
        accountMovements.Parameter<string>("DateTo");
        accountMovements.Parameter<bool>("OnlyReconciled");
        accountMovements.Returns<FinancialAccountMovementsDto>();

        var financialReverse = modelBuilder.Action("FinancialDocumentsReverseSettlement");
        financialReverse.Parameter<Guid>("SettlementKey");
        financialReverse.Parameter<string>("Reason");
        financialReverse.Returns<IActionResult>();

        var financialCancel = modelBuilder.Action("FinancialDocumentsCancel");
        financialCancel.Parameter<Guid>("Key");
        financialCancel.Parameter<string>("Reason");
        financialCancel.Returns<IActionResult>();

        var financialRecalc = modelBuilder.Action("FinancialDocumentsRecalculateBalance");
        financialRecalc.Parameter<Guid>("Key");
        financialRecalc.Returns<FinancialDocumentRecalcResultDto>();

        // Adiantamento a contrato: o único documento LIQUIDÁVEL da Fase 1.
        var financialAdvance = modelBuilder.Action("FinancialAdvancesCreate");
        // Contrato opcional (spec 2026-10-19): sem ContractKey, o adiantamento é livre e exige Direction/CardCode/BranchCode.
        financialAdvance.Parameter<string>("ContractType").Optional();   // "Purchase" | "Sales" — string, nunca enum
        financialAdvance.Parameter<Guid>("ContractKey").Optional();
        financialAdvance.Parameter<string>("Direction").Optional();      // "Payable" | "Receivable" — string, nunca enum
        financialAdvance.Parameter<string>("CardCode").Optional();
        financialAdvance.Parameter<string>("BranchCode").Optional();
        financialAdvance.Parameter<double>("Amount");
        financialAdvance.Parameter<string>("DueDate");
        // Nasce pago (spec 2026-10-19): conta e data da baixa gravada junto.
        financialAdvance.Parameter<string>("FinancialAccountCode");
        financialAdvance.Parameter<string>("PaymentDate");
        financialAdvance.Parameter<string>("Comments").Optional();
        financialAdvance.Parameter<string>("CostCenterCode").Optional();
        financialAdvance.Parameter<string>("AccountingItemCode").Optional();
        financialAdvance.Parameter<string>("DistributionRuleCode").Optional();
        financialAdvance.Parameter<string>("LedgerAccountCode").Optional();
        financialAdvance.Returns<IActionResult>();

        // As três saídas de um adiantamento pago cujo contrato alguém quer cancelar: estornar a
        // baixa (FinancialDocumentsReverseSettlement, acima), devolver e revincular.
        // Nenhuma das duas recebe DINHEIRO como parâmetro: o valor devolvido é sempre o saldo
        // baixado, lido no servidor.
        var financialAdvanceRefund = modelBuilder.Action("FinancialAdvancesRefund");
        financialAdvanceRefund.Parameter<Guid>("DocumentKey");
        financialAdvanceRefund.Parameter<string>("FinancialAccountCode");
        financialAdvanceRefund.Parameter<string>("RefundDate");
        financialAdvanceRefund.Parameter<string>("DocumentReference").Optional();
        financialAdvanceRefund.Parameter<string>("Reason");
        financialAdvanceRefund.Returns<IActionResult>();

        var financialAdvanceRelink = modelBuilder.Action("FinancialAdvancesRelinkContract");
        financialAdvanceRelink.Parameter<Guid>("DocumentKey");
        financialAdvanceRelink.Parameter<string>("ContractType");   // "Purchase" | "Sales"
        financialAdvanceRelink.Parameter<Guid>("ContractKey");
        financialAdvanceRelink.Returns<IActionResult>();

        // Correção de vencimento: único campo mutável do documento financeiro na Fase 1.
        var financialSetDueDate = modelBuilder.Action("FinancialDocumentsSetDueDate");
        financialSetDueDate.Parameter<Guid>("Key");
        financialSetDueDate.Parameter<string>("DueDate");
        financialSetDueDate.Returns<IActionResult>();

        var financialTotals = modelBuilder.Function("FinancialDocumentsGetTotals");
        financialTotals.Parameter<string>("Direction");
        financialTotals.Parameter<string>("BranchCode").Optional();
        financialTotals.Returns<FinancialDocumentTotalsDto>();

        var salesInvoicesNfeXml = modelBuilder.Function("SalesInvoicesNfeXml");
        salesInvoicesNfeXml.Parameter<Guid>("Key");
        salesInvoicesNfeXml.Returns<IActionResult>();

        // DANFE em PDF da nota autorizada, lido da API do TaxPlus (só SAPB1 com TaxPlusApi).
        var salesInvoicesSapDanfe = modelBuilder.Function("SalesInvoicesSapDanfe");
        salesInvoicesSapDanfe.Parameter<Guid>("Key");
        salesInvoicesSapDanfe.Returns<IActionResult>();

        // DANFE em PDF da contra-nota emitida pelo SAP, lido da API do TaxPlus (só SAPB1 com TaxPlusApi).
        var purchaseInvoicesSapDanfe = modelBuilder.Function("PurchaseInvoicesSapDanfe");
        purchaseInvoicesSapDanfe.Parameter<Guid>("Key");
        purchaseInvoicesSapDanfe.Returns<IActionResult>();

        var purchaseInvoicesNfeXml = modelBuilder.Function("PurchaseInvoicesNfeXml");
        purchaseInvoicesNfeXml.Parameter<Guid>("Key");
        purchaseInvoicesNfeXml.Returns<IActionResult>();

        var salesInvoicesNfeCancellationXml = modelBuilder.Function("SalesInvoicesNfeCancellationXml");
        salesInvoicesNfeCancellationXml.Parameter<Guid>("Key");
        salesInvoicesNfeCancellationXml.Returns<IActionResult>();

        var purchaseInvoicesNfeCancellationXml = modelBuilder.Function("PurchaseInvoicesNfeCancellationXml");
        purchaseInvoicesNfeCancellationXml.Parameter<Guid>("Key");
        purchaseInvoicesNfeCancellationXml.Returns<IActionResult>();

        foreach (var prefix in new[] { "SalesInvoices", "PurchaseInvoices" })
        {
            var correctionXml = modelBuilder.Function($"{prefix}NfeCorrectionXml");
            correctionXml.Parameter<Guid>("Key");
            correctionXml.Parameter<int>("Sequence");
            correctionXml.Returns<IActionResult>();

            var voidNumberXml = modelBuilder.Function($"{prefix}NfeVoidNumberXml");
            voidNumberXml.Parameter<Guid>("Key");
            voidNumberXml.Returns<IActionResult>();
        }

        var financialByContract = modelBuilder.Function("FinancialDocumentsGetByContract");
        financialByContract.Parameter<string>("ContractType");
        financialByContract.Parameter<Guid>("ContractKey");
        financialByContract.ReturnsCollection<FinancialDocumentByContractDto>();

        // Títulos firmes de compra (spec 2026-10-13): composição no provisório, dação e encontro de contas.
        // ⚠️ Dinheiro em Edm.Double e data em string, como na baixa. Nenhum parâmetro é opcional: uma rota só por operação.
        var financialCompose = modelBuilder.Action("FinancialDocumentsCompose");
        financialCompose.Parameter<Guid>("Key");
        financialCompose.CollectionParameter<Guid>("ComposedKeys");
        financialCompose.Returns<IActionResult>();

        var financialUncompose = modelBuilder.Action("FinancialDocumentsUncompose");
        financialUncompose.Parameter<Guid>("CompositionKey");
        financialUncompose.Returns<IActionResult>();

        var financialDation = modelBuilder.Action("FinancialDocumentsDation");
        financialDation.Parameter<Guid>("Key");
        financialDation.Parameter<double>("Amount");
        financialDation.Parameter<string>("SettlementDate");
        financialDation.Parameter<string>("Notes");
        financialDation.Returns<IActionResult>();

        var financialNetting = modelBuilder.Action("FinancialDocumentsNetting");
        financialNetting.Parameter<Guid>("Key");
        financialNetting.Parameter<Guid>("CounterpartKey");
        financialNetting.Returns<IActionResult>();

        var financialComposition = modelBuilder.Function("FinancialDocumentsGetComposition");
        financialComposition.Parameter<Guid>("Key");
        financialComposition.Returns<FinancialDocumentCompositionDto>();

        // Compensação de adiantamento no provisório (spec 2026-10-14). Dinheiro em Edm.Double e data em string,
        // como na baixa. Nenhum parâmetro opcional: uma rota só. A transferência de crédito NÃO tem action (regra 12):
        // nasce só pelo revínculo desmembrado.
        var financialApplyAdvance = modelBuilder.Action("FinancialDocumentsApplyAdvance");
        financialApplyAdvance.Parameter<Guid>("Key");
        financialApplyAdvance.Parameter<Guid>("AdvanceKey");
        financialApplyAdvance.Parameter<double>("Amount");
        financialApplyAdvance.Parameter<string>("SettlementDate");
        financialApplyAdvance.Returns<IActionResult>();

        var financialAdvanceCandidates = modelBuilder.Function("FinancialDocumentsGetAdvanceCandidates");
        financialAdvanceCandidates.Parameter<Guid>("Key");
        financialAdvanceCandidates.ReturnsCollection<FinancialDocumentAdvanceCandidateDto>();

        var financialBacklog = modelBuilder.Action("FinancialDocumentsGenerateBacklog");
        financialBacklog.Parameter<string>("BranchCode").Optional();
        financialBacklog.Parameter<string>("FromDate");
        financialBacklog.Parameter<string>("ToDate");
        financialBacklog.Parameter<bool>("DryRun");
        financialBacklog.Returns<FinancialDocumentBacklogResultDto>();

        // Spec 2026-10-15 (regra 19): firmes a receber dos documentos de saída confirmados antes do deploy.
        var salesFirmBacklog = modelBuilder.Action("FinancialDocumentsGenerateSalesFirmBacklog");
        salesFirmBacklog.Parameter<string>("BranchCode").Optional();
        salesFirmBacklog.Parameter<string>("FromDate");
        salesFirmBacklog.Parameter<string>("ToDate");
        salesFirmBacklog.Parameter<bool>("DryRun");
        salesFirmBacklog.Returns<SalesFirmBacklogResultDto>();

        modelBuilder
            .Action("PurchaseContractsTotals")
            .Returns<PurchaseContractTotalsResponseDto>()
            .Parameter<Guid>("Key");
        
        modelBuilder
            .Action("PurchaseContractsWithdrawApproval")
            .Parameter<Guid>("key");
        
        modelBuilder
            .Action("PurchaseContractsSendApproval")
            .Parameter<Guid>("key"); 
        
        modelBuilder
            .Action("PurchaseContractsCopy")
            .Parameter<Guid>("key");
        
        var shippingOrders  = modelBuilder.EntitySet<ShippingOrder>("ShippingOrders");
        shippingOrders.EntityType
            .Action("Shipped")
            .Parameter<Guid>("key");
        
        shippingOrders.EntityType
            .Action("Cancel")
            .Parameter<Guid>("key");
        
    }
}
