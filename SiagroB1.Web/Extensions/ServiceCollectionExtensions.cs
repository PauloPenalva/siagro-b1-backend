using Microsoft.Extensions.DependencyInjection.Extensions;
using SiagroB1.Application.Jobs;
using SiagroB1.Application.Jobs.Companies;
using SiagroB1.Application.Services.FiscalInventory;
using SiagroB1.Application.Services.FiscalStock;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.Companies;
using SiagroB1.Application.Services.CompanySignatories;
using SiagroB1.Application.Services.BusinessPartnerSignatories;
using SiagroB1.Application.Services.ContractDrafts;
using SiagroB1.Application.Services.ContractTemplates;
using SiagroB1.Application.Services.DocNumbers;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.PaymentConditions;
using SiagroB1.Application.Services.WithholdingTaxSettings;
using SiagroB1.Application.Services.MenuItem;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.NfeEmail;
using SiagroB1.Application.Services.Notifications;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Domain.Interfaces.Notifications;
using SiagroB1.Application.Services.OwnershipTransfers;
using SiagroB1.Application.Services.Permissions;
using SiagroB1.Application.Services.ProcessingCosts;
using SiagroB1.Application.Services.Profiles;
using SiagroB1.Application.Services.ProfilesRoles;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.PurchaseDischarges;
using SiagroB1.Application.Services.PurchaseFiscalReconciliations;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.Roles;
using SiagroB1.Application.Services.RolesMenus;
using SiagroB1.Application.Services.RolesPermissions;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Services.ShipmentBilling;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShippingOrders;
using SiagroB1.Application.Services.ShippingTransactions;
using SiagroB1.Application.Services.StorageAddresses;
using SiagroB1.Application.Services.RoyaltyWriteOffs;
using SiagroB1.Application.Services.StorageEntryTransactions;
using SiagroB1.Application.Services.StorageCustody;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Application.Services.StorageInvoices;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Services.Security;
using SiagroB1.Security.Shared;
using SiagroB1.Application.Services.Users;
using SiagroB1.Application.Services.UserTruckScales;
using SiagroB1.Application.Services.UsersProfiles;
using SiagroB1.Application.Services.WarehouseReconciliations;
using SiagroB1.Application.Services.WeighingTickets;
using SiagroB1.Application.Interfaces;
using SiagroB1.Commons.Scales;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Web.Sockets;
using SiagroB1.Web.Sockets.TruckScale;
using BranchService = SiagroB1.Application.Services.BranchService;

namespace SiagroB1.Web.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSapServices(this IServiceCollection services)
    {
        services.AddScoped<IBusinessPartnerService, Application.Services.SAP.BusinessPartnerService>();
        services.AddScoped<IItemService, Application.Services.SAP.ItemService>();
        services.AddScoped<IUnitOfMeasureService, Application.Services.SAP.UnitOfMeasureService>();
        services.AddScoped<IAgentService, Application.Services.SAP.AgentService>();
        services.AddScoped<IWarehouseService, Application.Services.SAP.WarehouseService>();
        services.AddScoped<ICostCenterService, Application.Services.SAP.CostCenterService>();
        services.AddScoped<ILedgerAccountService, Application.Services.SAP.LedgerAccountService>();
        services.AddScoped<IUsage, Application.Services.SAP.UsageService>();
        services.AddScoped<IPaymentConditionLookup, Application.Services.SAP.SapPaymentConditionLookup>();
        // GAC-1226 cobertura fiscal: valor da nota do SAP nos vínculos (lê INV1/RIN1 pelo SapErpDbContext, só em SAPB1).
        services.AddScoped<Application.Services.FiscalCoverage.FiscalCoverageSapAmountService>();
        // GAC-1226 parte B (S-4): unidade de venda do item (OITM.SalUnitMsr) para a devolução do cliente só aceitar KG.
        services.AddScoped<Application.Services.SAP.SapItemSalesUnitReader>();

        return services;
    }
    
    /// <summary>
    /// SAPB1 (GAC-1226 fatia 2): "Transmitir NF-e" efetiva o esboço no SAP, e o "Informar Nota Fiscal" da devolução lança a
    /// nota do cliente como nota de crédito de sequência externa pelo MESMO núcleo de efetivação — por isso o serviço do
    /// "Transmitir" também é registrado pela classe concreta (uma instância por escopo para as duas entradas).
    /// </summary>
    public static IServiceCollection AddSapSalesReturnTaxDocument(this IServiceCollection services)
    {
        services.AddScoped<Application.Services.SAP.SapSalesInvoiceIssueService>();
        services.AddScoped<Application.Services.Nfe.ISalesInvoiceNfeIssuer>(sp =>
            sp.GetRequiredService<Application.Services.SAP.SapSalesInvoiceIssueService>());
        // Concreta + interface na MESMA instância do escopo: a devolução do cliente usa RegisterNewAsync/CompensateNewAsync.
        services.AddScoped<Application.Services.SAP.SapSalesReturnTaxDocumentService>();
        services.AddScoped<Application.Services.SalesInvoices.ISalesReturnErpTaxDocument>(sp =>
            sp.GetRequiredService<Application.Services.SAP.SapSalesReturnTaxDocumentService>());
        return services;
    }

    /// <summary>
    /// SAPB1 (GAC-1226 fatia 3): confirmar o Documento de Entrada acompanhado lança a nota do fornecedor no SAP como nota
    /// de entrada (A/P invoice), lendo OPCH/PCH1/PCH4 pelo banco da empresa. Depende do <c>SapErpDbContext</c>, da Service
    /// Layer e do registro de pedidos, registrados no bloco SAPB1 do Program.
    /// </summary>
    public static IServiceCollection AddSapPurchaseInvoiceDocument(this IServiceCollection services)
    {
        services.AddScoped<Application.Services.SAP.SapPurchaseInvoiceReader>();
        // Produtor rural na filial com contra-nota fica só no Siagro (fatia 4): o lançamento consulta a regra.
        services.AddScoped<Application.Services.SAP.SapRuralProducerNoteRule>();
        // "Dar entrada" da caixa de recebidos (GAC-1226 A2): a fonte do add-on vem de AddSapFiscalAddon e é opcional.
        services.AddScoped<Application.Services.SAP.ReceivedDocuments.ReceivedDfeEntryPreviewService>();
        services.AddScoped<Application.Services.SAP.ReceivedDocuments.ReceivedDfeAdoptService>();
        // "Confirmar e gerar contra-nota" da entrada do produtor (GAC-1226 A2).
        services.AddScoped<Application.Services.PurchaseInvoices.PurchaseInvoicesProducerEntryService>();
        // "Gerar contra-nota" em SAPB1: sugere a retenção pela última contra-nota do produtor no SAP.
        services.AddScoped<Application.Services.SAP.SapCounterNoteWithholdingSuggestion>();
        // Fatia 5: "Devolver" em SAPB1 desconta o devolvido no SAP por fora.
        services.AddScoped<Application.Services.SAP.SapPurchaseReturnBalance>();
        services.AddScoped<Application.Services.PurchaseInvoices.IPurchaseInvoiceErpDocument,
            Application.Services.SAP.SapPurchaseInvoicePostService>();
        // A sincronização acompanha a nota lançada (cancelada no SAP, tentativa anterior); a rodada a chama se existir.
        services.AddScoped<Application.Services.SAP.SapPurchaseInvoiceSyncService>();
        // Fatia 4: o retorno da NF-e da contra-nota emitida pelo SAP (ramo C da sincronização e "Atualizar situação").
        services.AddScoped<Application.Services.SAP.SapCounterNoteStatusApplier>();
        // Fatia 4: "Emitir NF-e" da contra-nota cria a nota de entrada no SAP (o add-on transmite). Sobrepõe o emissor
        // Sefaz, que AddApplicationServices registra com TryAdd (só vale no STANDALONE).
        services.AddScoped<Application.Services.SAP.SapCounterNoteIssueService>();
        // Fatia 5: a devolução de compra cria a nota de crédito no SAP; o despachante escolhe entre as duas.
        services.AddScoped<Application.Services.SAP.SapPurchaseReturnIssueService>();
        services.AddScoped<Application.Services.SAP.SapPurchaseInvoiceNfeIssuerDispatcher>();
        services.AddScoped<IPurchaseInvoiceNfeIssuer>(sp =>
            sp.GetRequiredService<Application.Services.SAP.SapPurchaseInvoiceNfeIssuerDispatcher>());
        return services;
    }

    public static IServiceCollection AddStandAloneServices(this IServiceCollection services)
    {
        services.AddScoped<IBusinessPartnerService, Application.Services.BusinessPartnerService>();
        services.AddScoped<INfeEmailRecipientResolver, NfeEmailRecipientResolver>();
        services.AddScoped<IItemService, Application.Services.ItemService>();
        services.AddScoped<IUnitOfMeasureService, Application.Services.UnitOfMeasureService>();
        services.AddScoped<IAgentService, Application.Services.AgentService>();
        services.AddScoped<IWarehouseService, Application.Services.WarehouseService>();
        services.AddScoped<IBusinessPartnerAddressService, Application.Services.BusinessPartnerAddressService>();
        services.AddScoped<ICostCenterService, Application.Services.CostCenterService>();
        services.AddScoped<ILedgerAccountService, Application.Services.LedgerAccountService>();
        services.AddScoped<IUsage, Application.Services.UsageService>();
        // Histórico de NF-e do legado (Caché): só existe em STANDALONE.
        services.AddScoped<Application.Services.LegacyNfes.LegacyNfeGetService>();
        // Carga de títulos e baixas do legado: só STANDALONE (e ainda ligada por Migration:LegacyImportEnabled).
        services.AddScoped<Application.Services.Financials.LegacyImport.FinancialLegacyImportService>();
        services.AddScoped<IPaymentConditionLookup, Application.Services.PaymentConditions.LocalPaymentConditionLookup>();
        // Sem ERP: o documento de saída não tem esboço de nota em lugar nenhum (GAC-1226 parte B).
        services.AddScoped<Application.Services.SalesInvoices.ISalesInvoiceErpDraft, Application.Services.SalesInvoices.NullSalesInvoiceErpDraft>();
        // Sem ERP: a nota que o cliente emitiu para a devolução só fica no Siagro (GAC-1226 §6.4).
        services.AddScoped<Application.Services.SalesInvoices.ISalesReturnErpTaxDocument, Application.Services.SalesInvoices.NullSalesReturnErpTaxDocument>();
        // Sem ERP: confirmar o Documento de Entrada não lança nota em lugar nenhum (GAC-1226 fatia 3).
        services.AddScoped<Application.Services.PurchaseInvoices.IPurchaseInvoiceErpDocument, Application.Services.PurchaseInvoices.NullPurchaseInvoiceErpDocument>();
        // "Transmitir NF-e": o Siagro assina e envia à SEFAZ (GAC-1226 parte B; em SAPB1, efetiva o esboço no SAP).
        services.AddScoped<Application.Services.Nfe.ISalesInvoiceNfeIssuer, Application.Services.Nfe.SefazSalesInvoiceNfeIssuer>();
        // "Cancelar NF-e": o Siagro envia o evento à SEFAZ (GAC-1226; em SAPB1, pelo TaxPlus — ver AddSapFiscalAddon).
        services.AddScoped<Application.Services.Nfe.ISalesInvoiceNfeCanceller, Application.Services.Nfe.SefazSalesInvoiceNfeCanceller>();
        // "Cancelar NF-e" do Documento de Entrada: evento à SEFAZ (GAC-1226 fatia 4; em SAPB1, ver AddSapFiscalAddon).
        services.AddScoped<Application.Services.Nfe.IPurchaseInvoiceNfeCanceller, Application.Services.Nfe.SefazPurchaseInvoiceNfeCanceller>();

        return services;
    }
    
    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        // "Informar Nota Fiscal" da devolução (GAC-1226 §6.4): nos dois modos; o registro no ERP (ISalesReturnErpTaxDocument)
        // é do modo — nulo no STANDALONE, nota de crédito no SAP (AddSapSalesReturnTaxDocument).
        services.AddScoped<Application.Services.SalesInvoices.SalesReturnInformTaxDocumentService>();
        services.AddScoped<Application.Services.SalesInvoices.CustomerTaxDocumentChecks>();

        // websocket da balança rodoviária
        // Janela de 3 s com no mínimo 5 amostras; sem leitura por 2 s a balança é dada como offline.
        services.AddSingleton(new LiveReadingStore(
            window: TimeSpan.FromSeconds(3),
            minimumSamples: 5,
            offlineAfter: TimeSpan.FromSeconds(2)));

        services.AddSingleton<TruckScaleHub>();
        services.AddScoped<ScaleConfigProvider>();

        // commons services ( services folder )
        // Sempre AppDbContext, independente do modo ERP (SAPB1/STANDALONE) — não pertence a
        // nenhum forkeamento acima porque este dado não existe no SAP.
        services.AddScoped<IItemComplementService, ItemComplementService>();
        services.AddScoped<IWarehouseComplementService, WarehouseComplementService>();
        services.AddScoped<IBranchService, BranchService>();
        // Dimensões gerenciais: as tabelas locais existem nos dois modos (no SAPB1 ficam sem uso);
        // o que depende delas é registrado aqui para resolver em qualquer modo.
        services.AddScoped<IAccountingItemService, Application.Services.Accounting.AccountingItemService>();
        services.AddScoped<IDistributionRuleService, Application.Services.Accounting.DistributionRuleService>();
        services.AddScoped<Application.Services.Accounting.DistributionRuleExpander>();
        // Núcleo contábil (calendário, lançamentos): só exposto em STANDALONE pelos controllers.
        services.AddScoped<SiagroB1.Infra.Accounting.AccountingPeriodGuard>();
        services.AddScoped<Application.Services.Accounting.IAccountingPeriodsService, Application.Services.Accounting.AccountingPeriodsService>();
        services.AddScoped<Application.Services.Accounting.IAccountingSettingsService, Application.Services.Accounting.AccountingSettingsService>();
        services.AddScoped<Application.Services.SpedFiscal.ISpedFiscalSettingsService, Application.Services.SpedFiscal.SpedFiscalSettingsService>();
        services.AddScoped<Application.Services.Ecd.IEcdSettingsService, Application.Services.Ecd.EcdSettingsService>();
        services.AddScoped<Application.Services.Ecf.IEcfSettingsService, Application.Services.Ecf.EcfSettingsService>();
        services.AddScoped<Application.Services.Ecf.EcfPartnerService>();
        services.AddScoped<Application.Services.Ecf.EcfAdjustmentService>();
        services.AddScoped<Application.Services.Accounting.IJournalEntryPostingService, Application.Services.Accounting.JournalEntryPostingService>();
        services.AddScoped<Application.Services.Accounting.IJournalEntriesService, Application.Services.Accounting.JournalEntriesService>();
        services.AddScoped<Application.Services.Accounting.Postings.IStandardPostingsService, Application.Services.Accounting.Postings.StandardPostingsService>();
        services.AddScoped<Application.Services.Accounting.Postings.IAccountingPostingService, Application.Services.Accounting.Postings.AccountingPostingService>();
        services.AddScoped<Application.Services.Accounting.Offline.IOfflinePostingSource, Application.Services.Accounting.Offline.PurchaseInvoiceOfflineSource>();
        services.AddScoped<Application.Services.Accounting.Offline.IOfflinePostingSource, Application.Services.Accounting.Offline.SalesInvoiceOfflineSource>();
        services.AddScoped<Application.Services.Accounting.Offline.IOfflinePostingSource, Application.Services.Accounting.Offline.FinancialOfflineSource>();
        services.AddScoped<Application.Services.Accounting.IManagementViewsService, Application.Services.Accounting.ManagementViewsService>();
        services.AddScoped<Application.Services.Accounting.IResultClosingService, Application.Services.Accounting.ResultClosingService>();
        services.AddScoped<Application.Services.Accounting.Offline.IOfflinePostingService, Application.Services.Accounting.Offline.OfflinePostingService>();
        services.AddScoped<Application.Jobs.OfflinePostingJob>();
        services.AddScoped<Application.Services.Accounting.AccountingAssignmentValidator>();
        services.AddScoped<Application.Services.Accounting.AccountingAssignmentDefaultsResolver>();
        services.AddScoped<Application.Services.Accounting.AccountingAssignmentGuard>();
        services.AddScoped<IHarvestSeasonService, HarvestSeasonService>();
        services.AddScoped<LogisticRegionService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketInstrumentService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketQuoteService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketDailyCloseService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketPermissionGuard>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketDestinationService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketFreightRateService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketPriceTableService>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketPriceTableLineService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketCounterpartyService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketCounterpartyAccountService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketBrokerStatementService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketFuturesTradeService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketDerivativesPositionService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketFxHedgeService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketEfpFixations>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketEfpService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketEfpFixationScope>();
        services.AddScoped<SiagroB1.Application.Services.Market.Hedges.MarketEfpFixationGuard>();
        services.AddScoped<SiagroB1.Application.Services.Market.MarketTradingSettingsService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Pricing.MarketPriceGridService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Tickets.MarketTradeTicketContractService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Tickets.MarketTradeTicketService>();
        services.AddSingleton<SiagroB1.Application.Services.Market.Tickets.KeyedAsyncLock>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketCommodityService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketCommodityItemService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketCommodityMonthService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketExposureLimitService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketContractFxLockService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketContractMarketDataService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketPhysicalExposureService>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketPositionService>();
        services.AddSingleton<SiagroB1.Commons.Market.MarketExposureCache>();
        services.AddScoped<MarketDailyCloseJob>();
        services.AddScoped<SiagroB1.Application.Services.Market.Position.MarketLimitAlertService>();
        services.AddScoped<MarketLimitAlertJob>();
        services.AddScoped<SiagroB1.Application.Services.Market.CmaSettingsService>();
        services.AddSingleton<SiagroB1.Commons.Market.LiveQuoteStore>();
        // A URL do login da CMA leva usuário e senha: sem os loggers padrão do HttpClient (que registram a URI).
        services.AddHttpClient<SiagroB1.Application.Services.Market.Cma.ICmaStreamerClient, SiagroB1.Application.Services.Market.Cma.CmaStreamerClient>(
            client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan).RemoveAllLoggers();
        services.AddSingleton<SiagroB1.Application.Services.Market.Cma.ICmaCompanyScope, SiagroB1.Web.Market.CmaCompanyScope>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SiagroB1.Web.Market.MarketQuotesSseWriter>();
        services.AddScoped<IProcessingServiceService, ProcessingServiceService>();
        services.AddScoped<IPurchaseContractService, PurchaseContractService>();
        services.AddScoped<IStateService, StateService>();
        services.AddScoped<ITaxService, TaxService>();
        services.AddScoped<ITruckDriverService, TruckDriverService>();
        services.AddScoped<ITruckService, TruckService>();
        services.AddScoped<SiagroB1.Application.Services.Transport.TruckCombinationService>();
        services.AddScoped<SiagroB1.Application.Services.Transport.BranchTransportSettingsService>();
        services.AddHttpClient<SiagroB1.Application.Services.Transport.IAverbaClient, SiagroB1.Application.Services.Transport.AverbaClient>(
            client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<IWeighingTicketService, WeighingTicketService>();
        services.AddScoped<IQualityAttribService, QualityAttribService>();
        services.AddScoped<TruckScaleService>();
        
        // environment setup
        services.AddScoped<SystemSetupService>();
        
        // users
        // A política de senha é do Security e já era registrada no Gateway (reset por e-mail e
        // perfil); o Web precisa dela porque a criação do usuário também valida a senha.
        services.AddSingleton<PasswordPolicy>();
        services.AddScoped<UsersCreateService>();
        services.AddScoped<UsersUpdateService>();
        services.AddScoped<UsersGetService>();
        services.AddScoped<UsersDeleteService>();
        
        // menu items
        services.AddScoped<MenuItemsCreateService>();
        services.AddScoped<MenuItemsUpdateService>();
        services.AddScoped<MenuItemsDeleteService>();
        services.AddScoped<MenuItemsGetService>();
        
        // permissions
        services.AddScoped<PermissionsCreateService>();
        services.AddScoped<PermissionsUpdateService>();
        services.AddScoped<PermissionsGetService>();
        services.AddScoped<PermissionsDeleteService>(); 
        
        // roles
        services.AddScoped<RolesCreateService>();
        services.AddScoped<RolesUpdateService>();
        services.AddScoped<RolesGetService>();
        services.AddScoped<RolesDeleteService>();
        
        // roles permissions
        services.AddScoped<RolesPermissionsCreateService>();
        services.AddScoped<RolesPermissionsUpdateService>();
        services.AddScoped<RolesPermissionsGetService>();
        services.AddScoped<RolesPermissionsDeleteService>();
        
        // roles menus
        services.AddScoped<RolesMenusCreateService>();
        services.AddScoped<RolesMenusUpdateService>();
        services.AddScoped<RolesMenusGetService>();
        services.AddScoped<RolesMenusDeleteService>();
        
        // profiles
        services.AddScoped<ProfilesCreateService>();
        services.AddScoped<ProfilesUpdateService>();
        services.AddScoped<ProfilesDeleteService>();
        services.AddScoped<ProfilesGetService>();
        
        // profiles roles
        services.AddScoped<ProfilesRolesCreateService>();
        services.AddScoped<ProfilesRolesUpdateService>();
        services.AddScoped<ProfilesRolesDeleteService>();
        services.AddScoped<ProfilesRolesGetService>();

        // users profiles
        services.AddScoped<UsersProfilesCreateService>();
        services.AddScoped<UsersProfilesUpdateService>();
        services.AddScoped<UsersProfilesDeleteService>();
        services.AddScoped<UsersProfilesGetService>();
        
        // companies
        services.AddScoped<CompaniesCreateService>();
        services.AddScoped<CompaniesDeleteService>();
        services.AddScoped<CompaniesGetService>();
        services.AddScoped<CompaniesUpdateService>();
        services.AddScoped<ICompanyDatabaseProbe, CompanyDatabaseProbe>();
        services.AddScoped<CompaniesTestConnectionService>();
        services.AddScoped<CompanyLogoService>();

        // doc numbers
        services.AddScoped<DocNumberSequenceService>();
        services.AddScoped<DocNumberGetInfoByTransactionCodeService>();
        services.AddScoped<DocNumberService>();
        
        // processing costs
        services.AddScoped<IProcessingCostDryingDetailService, ProcessingCostDryingDetailService>();
        services.AddScoped<IProcessingCostDryingParameterService, ProcessingCostDryingParameterService>();
        services.AddScoped<IProcessingCostQualityParameterService, ProcessingCostQualityParameterService>();
        services.AddScoped<IProcessingCostServiceDetailService, ProcessingCostServiceDetailService>();
        services.AddScoped<IProcessingCostService, ProcessingCostService>();
        services.AddScoped<IProcessingCostCsvImportService, ProcessingCostCsvImportService>();

        // notifications
        services.AddScoped<ContractNotificationOutboxService>();
        services.AddScoped<ContractNotificationPayloadBuilder>();
        services.AddScoped<NotificationRecipientResolver>();
        services.AddScoped<NotificationGroupsService>();
        services.AddScoped<NotificationGroupMembersService>();
        services.AddScoped<NotificationGroupSubscriptionsService>();
        services.AddScoped<NotificationOutboxGetService>();
        services.AddScoped<NotificationDeliveryLogsGetService>();
        services.AddScoped<NotificationOutboxResendService>();
        services.AddScoped<IContractNotificationDispatchJob, ContractNotificationDispatchJob>();
        services.AddScoped<IContractNotificationSweepJob, ContractNotificationSweepJob>();
        services.AddScoped<NfeEmailDispatchJob>();
        services.AddScoped<NfeEmailSweepJob>();
        services.AddScoped<ReceivedDfeSyncJob>();
        // Cópia das NF-e recebidas do add-on fiscal (GAC-1226). Nos dois modos: a fonte e a configuração do SAP só existem em
        // SAPB1 e chegam opcionais; sem elas o serviço não faz nada.
        services.AddScoped<SiagroB1.Application.Services.SAP.ReceivedDocuments.ISapReceivedDocumentSyncLock,
            SiagroB1.Application.Services.SAP.ReceivedDocuments.SqlServerSapReceivedDocumentSyncLock>();
        services.AddScoped<SiagroB1.Application.Services.SAP.ReceivedDocuments.SapReceivedDocumentSyncService>();
        services.AddScoped<SapReceivedDocumentSyncJob>();
        services.AddScoped<IDfeSyncLock, SqlServerDfeSyncLock>();
        services.AddScoped<ReceivedDfeSyncService>();
        services.AddScoped<ReceivedDfeManifestService>();
        services.AddScoped<ReceivedDfeXmlService>();
        services.AddScoped<ReceivedDfesGetService>();
        services.AddScoped<SiagroB1.Application.Services.SAP.ReceivedDocuments.SapReceivedDfesQueryService>();

        // purchase contracts
        services.AddScoped<PurchaseContractsRecalculateBalanceService>();
        services.AddScoped<PurchaseContractsCloseService>();
        services.AddScoped<PurchaseContractsSetSignatureStatusService>();
        services.AddScoped<PurchaseContractsSetPaymentReleaseStatusService>();
        services.AddScoped<PurchaseContractsSetDepartmentReleaseService>();
        services.AddScoped<PurchaseContractsReopenService>();
        services.AddScoped<PurchaseContractsAllocationCreateService>();
        services.AddScoped<PurchaseContractsAllocationDeleteService>();
        services.AddScoped<PurchaseContractsAllocationGetService>();
        services.AddScoped<PurchaseTransactionsChangeSupplierService>();
        services.AddScoped<PurchaseContractsApprovalService>();
        services.AddScoped<PurchaseContractsBrokersCreateService>();
        services.AddScoped<PurchaseContractsBrokersDeleteService>();
        services.AddScoped<PurchaseContractsBrokersGetService>();
        services.AddScoped<PurchaseContractsBrokersUpdateService>();
        services.AddScoped<PurchaseContractsCopyService>();
        services.AddScoped<PurchaseContractsCreateService>();
        services.AddScoped<PurchaseContractsDeleteService>();
        services.AddScoped<PurchaseContractsGetService>();
        services.AddScoped<PurchaseContractsGetShipmentReleasesAvailableService>();
        services.AddScoped<PurchaseContractsFixedVolumeService>();
        services.AddScoped<PurchaseContractsPriceFixationsApprovalService>();
        services.AddScoped<PurchaseContractsPriceFixationsCancelService>();
        services.AddScoped<PurchaseContractsPriceFixationCreateService>();
        services.AddScoped<PurchaseContractsPriceFixationsRejectService>();
        services.AddScoped<PurchaseContractsPriceFixationDeleteService>();
        services.AddScoped<PurchaseContractsPriceFixationsGetService>();
        services.AddScoped<PurchaseContractsPriceFixationsUpdateService>();
        services.AddScoped<PurchaseContractsWashedOutVolumeService>();
        services.AddScoped<PurchaseContractsWashoutCreateService>();
        services.AddScoped<PurchaseContractsWashoutApprovalService>();
        services.AddScoped<PurchaseContractsWashoutRejectService>();
        services.AddScoped<PurchaseContractsWashoutReverseService>();
        services.AddScoped<PurchaseContractsWashoutsGetService>();
        services.AddScoped<PurchaseContractsQualityParametersCreateService>();
        services.AddScoped<PurchaseContractsQualityParametersDeleteService>();
        services.AddScoped<PurchaseContractsQualityParametersGetService>();
        services.AddScoped<PurchaseContractsQualityParametersUpdateService>();
        services.AddScoped<PurchaseContractsRejectService>();
        services.AddScoped<PurchaseContractsCancelService>();
        services.AddScoped<PurchaseContractsSendApprovalService>();
        services.AddScoped<PurchaseContractsTaxesCreateService>();
        services.AddScoped<PurchaseContractsTaxesDeleteService>();
        services.AddScoped<PurchaseContractsTaxesGetService>();
        services.AddScoped<PurchaseContractsTaxesUpdateService>();
        services.AddScoped<PurchaseContractsTotalsService>();
        services.AddScoped<PurchaseContractsUpdateService>();
        services.AddScoped<PurchaseContractsWithdrawApprovalService>();
        services.AddScoped<PurchaseContractsGetAllocationsByContractService>();
        services.AddScoped<PurchaseContractsChangeLogService>();
        services.AddScoped<PurchaseContractsChangeLogsGetService>();
        services.AddScoped<PurchaseContractsAttachmentsCreateService>();
        services.AddScoped<PurchaseContractsAttachmentsDeleteService>();
        services.AddScoped<PurchaseContractsAttachmentsGetService>();
        services.AddScoped<PurchaseContractsCommentCreateService>();
        services.AddScoped<PurchaseContractsCommentUpdateService>();
        services.AddScoped<PurchaseContractsCommentDeleteService>();
        services.AddScoped<PurchaseContractsCommentsGetService>();

        // sales contracts
        services.AddScoped<SalesContractsApprovalService>();
        services.AddScoped<SalesContractFiscalComplementService>();
        services.AddScoped<SalesContractsCopyService>();
        services.AddScoped<SalesContractsCreateService>();
        services.AddScoped<SalesContractsDeleteService>();
        services.AddScoped<SalesContractsGetService>();
        services.AddScoped<SalesContractsRejectService>();
        services.AddScoped<SalesContractsCancelService>();
        services.AddScoped<SalesContractsSendApprovalService>();
        services.AddScoped<SalesContractsTotalsService>();
        services.AddScoped<SalesContractsUpdateService>();
        services.AddScoped<SalesContractsWithdrawApprovalService>();
        services.AddScoped<SalesContractsGetAllocationsByContractService>();
        services.AddScoped<SalesContractsAttachmentsCreateService>();
        services.AddScoped<SalesContractsAttachmentsDeleteService>();
        services.AddScoped<SalesContractsAttachmentsGetService>();
        services.AddScoped<SalesContractsCloseService>();
        services.AddScoped<SalesContractsWashedOutVolumeService>();
        services.AddScoped<SalesContractsWashoutCreateService>();
        services.AddScoped<SalesContractsWashoutApprovalService>();
        services.AddScoped<SalesContractsWashoutRejectService>();
        services.AddScoped<SalesContractsWashoutReverseService>();
        services.AddScoped<SalesContractsWashoutsGetService>();
        services.AddScoped<SalesContractsSetSignatureStatusService>();
        services.AddScoped<SalesContractsReopenService>();
        services.AddScoped<SalesContractsGetShipmentReleasesAvailableService>();
        services.AddScoped<SalesContractsRecalculateBalanceService>();
        services.AddScoped<SalesContractsAllocationGetService>();
        services.AddScoped<SalesContractsAllocationCreateService>();
        services.AddScoped<SalesContractsAllocationCreateForReturnService>();
        services.AddScoped<SalesContractsAllocationDeleteForInvoiceService>();
        services.AddScoped<SalesContractsReallocationCreateService>();
        services.AddScoped<SalesContractsReallocationDeleteService>();
        services.AddScoped<SalesContractsGetReconciliationTargetsService>();
        services.AddScoped<SalesContractsGetNegativeBalancesService>();
        services.AddScoped<SalesContractsFixedVolumeService>();
        services.AddScoped<SalesContractsPriceFixationCreateService>();
        services.AddScoped<SalesContractsPriceFixationsApprovalService>();
        services.AddScoped<SalesContractsPriceFixationsRejectService>();
        services.AddScoped<SalesContractsPriceFixationsCancelService>();
        services.AddScoped<SalesContractsPriceFixationsUpdateService>();
        services.AddScoped<SalesContractsPriceFixationDeleteService>();
        services.AddScoped<SalesContractsPriceFixationsGetService>();
        services.AddScoped<SalesContractsChangeLogService>();
        services.AddScoped<SalesContractsChangeLogsGetService>();
        services.AddScoped<SalesContractsDeliveryLocationsCreateService>();
        services.AddScoped<SalesContractsDeliveryLocationsUpdateService>();
        services.AddScoped<SalesContractsDeliveryLocationsDeleteService>();
        services.AddScoped<SalesContractsDeliveryLocationsGetService>();
        services.AddScoped<SalesContractsCommentCreateService>();
        services.AddScoped<SalesContractsCommentUpdateService>();
        services.AddScoped<SalesContractsCommentDeleteService>();
        services.AddScoped<SalesContractsCommentsGetService>();

        // contract templates & signatories (minutas — fase 1)
        services.AddScoped<ContractTemplateService>();
        services.AddScoped<CompanySignatoryService>();
        services.AddScoped<BusinessPartnerSignatoryService>();

        // contract drafts (minutas — fase 1)
        services.AddScoped<ContractDraftPlaceholderResolver>();
        services.AddScoped<ContractDraftsLoader>();
        services.AddScoped<ContractDraftsCreateService>();
        services.AddScoped<ContractDraftsUpdateService>();
        services.AddScoped<ContractDraftsDeleteService>();
        services.AddScoped<ContractDraftsGetService>();
        services.AddScoped<ContractDraftsGetPdfService>();

        // contract drafts (minutas — fase 2, assinatura eletrônica)
        services.AddScoped<ContractDraftsSendToSignatureService>();
        services.AddScoped<ContractDraftsApplyProviderStateService>();
        services.AddScoped<ContractDraftsCancelService>();
        services.AddScoped<ContractDraftsRefreshStateService>();
        services.AddScoped<ContractDraftsReconcileJob>();
        services.AddScoped<CompanyScopedJobRunner>();

        // sales invoices
        services.AddScoped<SalesInvoicesCancelService>();
        services.AddScoped<SalesContractsAllocationCreateForFiscalAdjustmentService>();
        services.AddScoped<SalesInvoicesCfopResolveService>();
        services.AddScoped<SalesInvoicesUsageGuardService>();
        services.AddScoped<IbsCbsRatesService>();
        services.AddScoped<RuralContributionRatesService>();
        services.AddScoped<IFiscalInventoryOpeningBalancesService, FiscalInventoryOpeningBalancesService>();
        services.AddScoped<IFiscalStockAdjustmentsService, FiscalStockAdjustmentsService>();
        services.AddScoped<IFiscalStockPeriodsService, FiscalStockPeriodsService>();
        services.AddScoped<IFiscalStockPeriodLock, SqlServerFiscalStockPeriodLock>();
        services.AddScoped<SiagroB1.Infra.FiscalStock.FiscalStockLedgerLoader>();
        services.AddScoped<SiagroB1.Infra.FiscalStock.FiscalStockPeriodGuard>();
        services.AddScoped<MunicipalityService>();
        services.AddScoped<CountryService>();
        services.AddScoped<PaymentConditionsService>();
        services.AddScoped<WithholdingTaxSettingsService>();
        services.AddScoped<IcmsStateSettingsService>();
        services.AddScoped<IcmsItemStateRatesService>();
        services.AddScoped<NfeOptions>();
        services.AddScoped<BranchNfeSettingsService>();
        services.AddScoped<IEmailSettingsService, EmailSettingsService>();
        services.AddScoped<SiagroB1.Application.Services.SAP.SapIntegrationSettingsService>();
        services.AddScoped<INfeEmailOutboxService, NfeEmailOutboxService>();
        services.AddScoped<NfeEmailSendService>();
        services.AddScoped<NfeEmailMessagesGetService>();
        services.AddScoped<SupplierNfeAuthorizationService>();
        services.AddScoped<NfeNumberReservationService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.BranchCteSettingsService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteNumberReservationService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentDefaults>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsTaxApplyService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsSaveService>();
        services.AddScoped<SiagroB1.Application.Services.FreightOrders.FreightOrdersRecalculateService>();
        services.AddScoped<SiagroB1.Application.Services.FreightOrders.FreightOrdersSaveService>();
        services.AddScoped<SiagroB1.Application.Services.FreightOrders.FreightOrdersCloseService>();
        services.AddScoped<SiagroB1.Application.Services.FreightOrders.FreightOrdersCancelService>();
        services.AddScoped<SiagroB1.Application.Services.FreightOrders.FreightOrdersCreateCteService>();
        services.AddScoped<SiagroB1.Application.Services.FreightInvoices.FreightInvoiceEligibleCtesQuery>();
        services.AddScoped<SiagroB1.Application.Services.FreightInvoices.FreightInvoicesSaveService>();
        services.AddScoped<SiagroB1.Application.Services.FreightInvoices.FreightInvoicesIssueService>();
        services.AddScoped<SiagroB1.Application.Services.FreightInvoices.FreightInvoicesBatchCreateService>();
        services.AddScoped<SiagroB1.Application.Services.FreightInvoices.FreightInvoicesCancelService>();
        services.AddScoped<SiagroB1.Application.Services.FreightInvoices.FreightInvoicesRefreshStatusService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsImportNfeService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteReadinessValidator>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsConfirmService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsReopenService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsDiscardNumberService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteServiceContextFactory>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsTransmitService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsConsultService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteLifecycleHooks>();
        services.AddScoped<SiagroB1.Application.Services.Cte.ICteCancellationHook>(sp => sp.GetRequiredService<SiagroB1.Application.Services.Cte.CteLifecycleHooks>());
        services.AddScoped<SiagroB1.Application.Services.Cte.ICteAuthorizationHook>(sp => sp.GetRequiredService<SiagroB1.Application.Services.Cte.CteLifecycleHooks>());
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsCancelService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsEndorseService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteEndorsementCancellationService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteBatchService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteXmlZipService>();
        services.AddScoped<SiagroB1.Application.Jobs.CteBatchJob>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsGenerateTitleService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.TransportDocumentsCorrectionService>();
        services.AddScoped<SiagroB1.Application.Services.Cte.CteVoidNumbersService>();
        services.AddSingleton<SiagroB1.Fiscal.Cte.ICteSefazClient, SiagroB1.Fiscal.Cte.ZeusCteSefazClient>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.BranchMdfeSettingsService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.MdfeNumberReservationService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.MdfeServiceContextFactory>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.MdfeReadinessValidator>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.MdfeEligibleCtesQuery>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.CteManifestLinkQuery>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsCreateFromCtesService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsSaveService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsConfirmService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsReopenService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsDiscardNumberService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsTransmitService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsConsultService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsCloseService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsCloseBatchService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.MdfeXmlZipService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsIncludeDriverService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.TransportManifestsCancelService>();
        services.AddScoped<SiagroB1.Application.Services.Mdfe.MdfeNotClosedQueryService>();
        services.AddSingleton<SiagroB1.Fiscal.Mdfe.IMdfeSefazClient, SiagroB1.Fiscal.Mdfe.ZeusMdfeSefazClient>();

        // EFD-Reinf (R-1000/R-2055/R-2099/R-2098): só STANDALONE, conferido nos serviços.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SiagroB1.Fiscal.Reinf.IReinfClient>(_ => new SiagroB1.Fiscal.Reinf.ReinfHttpClient());
        services.AddSingleton<SiagroB1.Fiscal.Reinf.ReinfEventIdGenerator>();
        services.AddSingleton<SiagroB1.Fiscal.Reinf.ReinfSchemaValidator>();
        services.AddSingleton(new SiagroB1.Application.Services.Reinf.ReinfAppInfo(
            typeof(ServiceCollectionExtensions).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0]
            ?? typeof(ServiceCollectionExtensions).Assembly.GetName().Version?.ToString() ?? "1.0"));
        services.AddScoped<SiagroB1.Application.Services.Reinf.IReinfCertificateProvider, SiagroB1.Application.Services.Reinf.ReinfCertificateProvider>();
        services.AddScoped<SiagroB1.Application.Services.Reinf.ReinfAcquisitionCalculator>();
        services.AddScoped<SiagroB1.Application.Services.Reinf.ReinfSettingsService>();
        services.AddScoped<SiagroB1.Application.Services.Reinf.IReinfService, SiagroB1.Application.Services.Reinf.ReinfService>();
        services.AddScoped<SiagroB1.Application.Jobs.Reinf.ReinfBatchQueryJob>();
        services.AddScoped<NfeReadinessValidator>();
        services.AddScoped<SalesInvoiceNfeResultHandler>();
        services.AddScoped<SalesInvoicesNfeIssueService>();
        services.AddScoped<SalesInvoicesNfeConsultService>();
        services.AddScoped<SalesInvoicesNfeXmlDownloadService>();
        services.AddScoped<SalesInvoicesNfeCompleteConfirmationService>();
        services.AddScoped<SalesInvoiceNfeReturnBuilder>();
        services.AddScoped<SalesInvoicesNfeReturnCreateService>();
        services.AddScoped<SalesInvoicesCreateIcmsComplementService>();
        services.AddScoped<SalesInvoicesNfeReturnableItemsService>();
        services.AddScoped<PurchaseInvoicesNfeReturnCreateService>();
        services.AddScoped<PurchaseInvoicesCounterNoteCreateService>();
        services.AddScoped<StorageReturnReconciliationsService>();
        services.AddScoped<ShipmentReleasesStorageRemittanceSummaryService>();
        services.AddScoped<PurchaseInvoicesNfeReturnableItemsService>();
        services.AddScoped<PurchaseInvoiceNfeResultHandler>();
        services.AddScoped<PurchaseInvoicesNfeIssueService>();
        // "Emitir NF-e" da contra-nota: Sefaz no STANDALONE. TryAdd: em SAPB1 AddSapPurchaseInvoiceDocument (chamado antes)
        // já registrou a emissão pelo SAP (GAC-1226 fatia 4).
        services.TryAddScoped<IPurchaseInvoiceNfeIssuer, SefazPurchaseInvoiceNfeIssuer>();
        services.AddScoped<PurchaseInvoicesNfeConsultService>();
        services.AddScoped<PurchaseInvoicesNfeXmlDownloadService>();
        services.AddScoped<PurchaseInvoicesNfeCompleteConfirmationService>();
        services.AddScoped<SalesInvoiceNfeCancellationHandler>();
        services.AddScoped<SalesInvoicesNfeCancelService>();
        services.AddScoped<SalesInvoicesNfeCompleteCancellationService>();
        services.AddScoped<SalesInvoicesNfeCancellationXmlDownloadService>();
        services.AddScoped<PurchaseInvoiceNfeCancellationHandler>();
        services.AddScoped<PurchaseInvoicesNfeCancelService>();
        services.AddScoped<PurchaseInvoicesNfeCompleteCancellationService>();
        services.AddScoped<PurchaseInvoicesNfeCancellationXmlDownloadService>();
        services.AddScoped<SalesInvoicesNfeVoidNumberService>();
        services.AddScoped<SalesInvoicesNfeVoidNumberXmlDownloadService>();
        services.AddScoped<PurchaseInvoicesNfeVoidNumberService>();
        services.AddScoped<PurchaseInvoicesNfeVoidNumberXmlDownloadService>();
        services.AddScoped<SalesInvoicesNfeCorrectionService>();
        services.AddScoped<PurchaseInvoicesNfeCorrectionService>();
        services.AddScoped<SalesInvoicesNfeCorrectionXmlDownloadService>();
        services.AddScoped<PurchaseInvoicesNfeCorrectionXmlDownloadService>();
        services.AddScoped<SalesInvoicesNfeCorrectionsGetService>();
        services.AddScoped<PurchaseInvoicesNfeCorrectionsGetService>();
        // Sem estado: uma instância serve a todos (a configuração da Zeus é criada por chamada).
        services.AddSingleton<INfeSefazClient, ZeusNfeSefazClient>();
        services.AddScoped<TaxCalculationGate>();
        services.AddScoped<NfeIssuanceGate>();
        services.AddScoped<SalesInvoicesTaxApplyService>();
        services.AddScoped<SalesInvoicesFiscalComplementApplier>();
        services.AddScoped<PurchaseInvoicesTaxApplyService>();
        services.AddScoped<SalesInvoicesCreateService>();
        services.AddScoped<SalesInvoicesDeleteService>();
        services.AddScoped<SalesInvoicesGetService>();
        services.AddScoped<SalesInvoicesItemsCreateService>();
        services.AddScoped<SalesInvoicesItemsDeleteService>();
        services.AddScoped<SalesInvoicesItemsGetService>();
        services.AddScoped<SalesInvoicesItemsUpdateService>();
        services.AddScoped<PurchaseDischargeTransactionsSyncService>();
        services.AddScoped<PurchaseDischargesListService>();
        services.AddScoped<PurchaseFiscalReconciliationService>();
        services.AddScoped<SalesInvoicesUpdateService>();
        services.AddScoped<SalesInvoicesReturnableShipmentsService>();
        services.AddScoped<SalesInvoicesReturnService>();
        services.AddScoped<SalesInvoicesConfirmService>();
        services.AddScoped<SalesInvoiceTaxDocumentDuplicateGuard>();
        services.AddScoped<SalesInvoicesSetDocumentNumberService>();
        services.AddScoped<SalesInvoicesReverseConfirmService>();
        services.AddScoped<SalesInvoicesChangeLogService>();
        // GAC-1226 cobertura fiscal: varredura chamada no fim de cada rodada da sincronização com o SAP.
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalCoverageSweepService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalCoverageBackfillService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalKeyVerificationService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalCoverageSummaryService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalCoverageReverseLinkService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalCoverageCreateLinkService>();
        // GAC-1226 A1 (compra): quem carrega a cobertura e o vínculo à mão. O resolvedor tem a regra do produtor rural como
        // dependência opcional: ela só existe em SAPB1 (AddSapPurchaseInvoiceDocument); em STANDALONE o DI usa o padrão nulo.
        services.AddScoped<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageCarrierResolver>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageCreateLinkService>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageDistributeService>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoveragePlanService>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageSummaryService>();
        // Conversão da conciliação antiga ao gravar a configuração com a cobertura de compra ligada. Nos dois modos (o
        // SapIntegrationSettingsService a recebe opcional); fora do SAPB1 a leitura da chave dá nula e ela não faz nada.
        services.AddScoped<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageConversionService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalAccountingAdjustmentsCreateService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalAdjustmentLinksService>();
        // GAC-1226 parte A: emitir complemento/devolução fiscal. Recusa fora do SAPB1 pela chave; as dependências
        // (IUsage, ISalesInvoiceErpDraft) existem nos dois modos.
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.IFiscalAdjustmentLineLock,
            SiagroB1.Application.Services.FiscalCoverage.SqlServerFiscalAdjustmentLineLock>();
        // GAC-1226 I1: teto da devolução física descontando a devolução fiscal viva. Registrada nos dois modos: só age
        // em SAPB1 (lê a chave Erp); confirmação, recusa, retorno e a lista de recusáveis a recebem opcional.
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.PhysicalReturnFiscalGuard>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalAdjustmentsCreateService>();
        // GAC-1226 parte B: registrar a devolução do cliente. Registrado nos dois modos; a nota de crédito externa
        // (SapSalesReturnTaxDocumentService) só existe em SAPB1 e vem por GetService: no STANDALONE chega nula e a regra 1
        // recusa ("Os ajustes fiscais não estão ligados.").
        services.AddScoped(sp => new SiagroB1.Application.Services.FiscalCoverage.FiscalCustomerReturnCreateService(
            sp.GetRequiredService<SiagroB1.Infra.IUnitOfWork>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<SalesInvoicesCreateService>(),
            sp.GetRequiredService<SalesInvoicesConfirmService>(),
            sp.GetRequiredService<SiagroB1.Application.Services.FiscalCoverage.FiscalAdjustmentLinksService>(),
            sp.GetRequiredService<IUsage>(),
            sp.GetRequiredService<IItemService>(),
            sp.GetRequiredService<IBusinessPartnerService>(),
            sp.GetRequiredService<Application.Services.SalesInvoices.CustomerTaxDocumentChecks>(),
            sp.GetRequiredService<NfeIssuanceGate>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SiagroB1.Application.Services.FiscalCoverage.FiscalCustomerReturnCreateService>>(),
            sp.GetRequiredService<SiagroB1.Application.Services.FiscalCoverage.IFiscalAdjustmentLineLock>(),
            sp.GetService<Application.Services.SAP.SapSalesReturnTaxDocumentService>(),
            sp.GetService<Application.Services.SAP.SapItemSalesUnitReader>()));
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalAdjustmentsQueryService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.FiscalCoverageDocumentLockService>();
        services.AddScoped<SiagroB1.Application.Services.FiscalCoverage.NfeCancellationWarningService>();
        services.AddScoped<SalesInvoicesChangeLogsGetService>();
        services.AddScoped<SalesInvoicesCommentCreateService>();
        services.AddScoped<SalesInvoicesCommentUpdateService>();
        services.AddScoped<SalesInvoicesCommentDeleteService>();
        services.AddScoped<SalesInvoicesCommentsGetService>();

        // documento de entrada (NF de terceiro e emissão própria)
        services.AddScoped<PurchaseInvoicesGetService>();
        services.AddScoped<PurchaseInvoicesGetOriginItemsService>();
        services.AddScoped<PurchaseInvoicesGetComplementCandidatesService>();
        // GAC-1226 parte B: papel de entrega futura e NF mãe. Nos dois modos (só age em SAPB1 com a cobertura de compra ligada);
        // a regra do produtor rural é opcional e só existe em SAPB1, como no PurchaseCoverageCarrierResolver.
        services.AddScoped<SiagroB1.Application.Services.PurchaseFutureDelivery.PurchaseFutureDeliveryRules>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseFutureDelivery.PurchaseFutureDeliveryBalanceService>();
        // Ações do fiscal no documento confirmado: marcar NF mãe, encerrar/reabrir remessas e informar a NF mãe.
        services.AddScoped<SiagroB1.Application.Services.PurchaseFutureDelivery.PurchaseFutureDeliveryMarkMotherService>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseFutureDelivery.PurchaseFutureDeliveryCloseRemittancesService>();
        services.AddScoped<SiagroB1.Application.Services.PurchaseFutureDelivery.PurchaseFutureDeliverySetMotherService>();
        services.AddScoped<PurchaseInvoicesCreateService>();
        services.AddScoped<PurchaseInvoicesUpdateService>();
        services.AddScoped<PurchaseInvoicesDeleteService>();
        services.AddScoped<PurchaseInvoicesTransportedDocumentsService>();
        services.AddScoped<PurchaseInvoicesConfirmService>();
        services.AddScoped<PurchaseInvoicesReverseConfirmService>();
        services.AddScoped<PurchaseInvoicesCancelService>();
        services.AddScoped<PurchaseInvoicesImportXmlService>();
        services.AddScoped<PurchaseInvoicesItemsGetService>();
        services.AddScoped<PurchaseInvoicesItemsCreateService>();
        services.AddScoped<PurchaseInvoicesItemsUpdateService>();
        services.AddScoped<PurchaseInvoicesItemsDeleteService>();
        services.AddScoped<PurchaseInvoicesChangeLogService>();
        services.AddScoped<PurchaseInvoicesChangeLogsGetService>();
        services.AddScoped<PurchaseInvoicesCommentCreateService>();
        services.AddScoped<PurchaseInvoicesCommentUpdateService>();
        services.AddScoped<PurchaseInvoicesCommentDeleteService>();
        services.AddScoped<PurchaseInvoicesCommentsGetService>();

        // shipment billing
        services.AddScoped<ShipmentBillingCreateSalesInvoiceService>();
        services.AddScoped<SalesInvoiceLoadRemarksService>();
        services.AddScoped<ShipmentBillingTransactionGuardService>();
        services.AddScoped<ShippingTransactionsReverseService>();
        services.AddScoped<ShippingTransactionsChangeReleaseService>();
        services.AddScoped<ShippingReleaseChangeReconciliationGuard>();

        // shipment releases
        services.AddScoped<ShipmentReleasesRecalculateShippedService>();
        services.AddScoped<ShipmentReleasesRecalculateBalanceService>();
        services.AddScoped<ShipmentReleasesCloseService>();
        services.AddScoped<ShipmentReleasesReopenService>();
        services.AddScoped<ShipmentReleaseMovementGuardService>();
        services.AddScoped<ShipmentReleasesApprovationService>();
        services.AddScoped<ShipmentReleasesBalanceService>();
        services.AddScoped<ShipmentReleasesCancelationService>();
        services.AddScoped<ShipmentReleasesCreateService>();
        services.AddScoped<ShipmentReleasesCreateStorageRemittanceService>();
        services.AddScoped<StorageTransactionsCreateCustodyDocumentService>();
        services.AddScoped<StorageTransactionsCustodySummaryService>();
        services.AddScoped<ShipmentReleasesDeleteService>();
        services.AddScoped<ShipmentReleasesFromReturnService>();
        services.AddScoped<ShipmentReleasesGetService>();
        services.AddScoped<ShipmentReleasesUpdateService>();
        services.AddScoped<ShipmentReleasesPauseService>();
        services.AddScoped<ShipmentReleasesPurchaseContractsService>();

        // sales shipment releases
        services.AddScoped<SalesShipmentReleasesRecalculateShippedService>();
        services.AddScoped<SalesShipmentReleasesRecalculateBalanceService>();
        services.AddScoped<SalesShipmentReleasesCloseService>();
        services.AddScoped<SalesShipmentReleasesReopenService>();
        services.AddScoped<SalesShipmentReleaseMovementGuardService>();
        services.AddScoped<SalesShipmentReleasesApprovationService>();
        services.AddScoped<SalesShipmentReleasesCancelationService>();
        services.AddScoped<SalesShipmentReleasesCreateService>();
        services.AddScoped<SalesShipmentReleasesBackfillDeliveryLocationNameService>();
        services.AddScoped<SalesShipmentReleasesDeleteService>();
        services.AddScoped<SalesShipmentReleasesGetService>();
        services.AddScoped<SalesShipmentReleasesUpdateService>();
        services.AddScoped<SalesShipmentReleasesPauseService>();
        services.AddScoped<SalesShipmentReleasesGetAvailableService>();
        services.AddScoped<ShipmentLoadsCreateService>();
        services.AddScoped<ShipmentLoadsCancelService>();
        services.AddScoped<ShipmentLoadsGetService>();
        services.AddScoped<ShipmentLoadsMovementLogService>();
        services.AddScoped<ShipmentLoadsBillingGuardService>();
        services.AddScoped<ShipmentLoadsRecalculateInvoicedService>();
        services.AddScoped<ShipmentLoadsBalanceHookService>();
        services.AddScoped<ShipmentLoadsClosureHookService>();
        services.AddScoped<ShipmentLoadsUpdateService>();
        services.AddScoped<ShipmentLoadsDeleteService>();
        services.AddScoped<ShipmentLoadsAttachTransactionsService>();
        services.AddScoped<ShipmentLoadsShipService>();
        services.AddScoped<ShipmentLoadsDetachTransactionsService>();
        // GAC-1175 — carga de remoção
        services.AddScoped<ShipmentLoadsCompleteService>();
        services.AddScoped<ShipmentLoadsReopenService>();
        services.AddScoped<ShipmentLoadRefusalEffectsService>();
        services.AddScoped<ShipmentLoadRefusalCompleteService>();
        services.AddScoped<ShipmentLoadRefusalReopenService>();
        services.AddScoped<RefusalTaxDocumentRule>();
        services.AddScoped<ShipmentLoadsRefuseService>();
        services.AddScoped<ShipmentLoadsCancelRefusalService>();
        services.AddScoped<ShipmentLoadsRefusableDocumentsService>();
        services.AddScoped<ShipmentLoadsPendingRefusalService>();
        services.AddScoped<ShipmentLoadsGetAdvanceReleasesService>();
        services.AddScoped<ShipmentLoadsDismissFiscalAlertService>();
        // Encerrar a conferência que conclui a carga consulta antes SAP e add-on (GAC-1226 §8); a consulta é opcional e só
        // existe no SAPB1 (Program.cs).
        services.AddScoped<ShipmentLoadsDeliveryClosingCheckService>();
        services.AddScoped<ShipmentLoadsPurchaseLegsService>();
        services.AddScoped<ShipmentLoadsCompositionGuardService>();
        services.AddScoped<ShipmentLoadsChangeLogService>();
        services.AddScoped<ShipmentLoadsChangeLogsGetService>();
        services.AddScoped<ShipmentLoadsCommentCreateService>();
        services.AddScoped<ShipmentLoadsCommentUpdateService>();
        services.AddScoped<ShipmentLoadsCommentDeleteService>();
        services.AddScoped<ShipmentLoadsCommentsGetService>();
        services.AddScoped<ShipmentLoadsPlannedContractsGetService>();
        services.AddScoped<ShipmentLoadsPlannedContractAddService>();
        services.AddScoped<ShipmentLoadsPlannedContractRemoveService>();
        services.AddScoped<ShipmentLoadDischargesRecalculateService>();
        services.AddScoped<ShipmentLoadDischargesCreateService>();
        services.AddScoped<ShipmentLoadDischargesUpdateService>();
        services.AddScoped<ShipmentLoadDischargesDeleteService>();
        services.AddScoped<ShipmentLoadDischargesGetService>();
        services.AddScoped<ShipmentLoadAttachmentsCreateService>();
        services.AddScoped<ShipmentLoadAttachmentsGetService>();
        services.AddScoped<ShipmentLoadAttachmentsDeleteService>();
        // GAC-1181 — transbordo da carga
        services.AddScoped<ShipmentLoadsTransshipmentStartService>();
        services.AddScoped<ShipmentLoadsTransshipmentRegisterEntryService>();
        services.AddScoped<ShipmentLoadsTransshipmentAttachLotExitService>();
        services.AddScoped<ShipmentLoadsTransshipmentReverseService>();
        services.AddScoped<ShipmentLoadsTransshipmentCompleteService>();
        services.AddScoped<ShipmentLoadsTransshipmentReopenService>();
        services.AddScoped<ShipmentLoadsTransshipmentsGetService>();

        // shipping orders
        services.AddScoped<ShippingOrdersCancelService>();
        services.AddScoped<ShippingOrdersCreateService>();
        services.AddScoped<ShippingOrdersDeleteService>();
        services.AddScoped<ShippingOrdersGetService>();
        services.AddScoped<ShippingOrdersShippedService>();
        services.AddScoped<ShippingOrdersUpdateService>();
         
        // shipping transactions
        services.AddScoped<ShippingTransactionsCreateService>();

        // storage entry transactions (entrada de compra em armazenagem própria)
        services.AddScoped<StorageEntryTransactionsCreateService>();
        services.AddScoped<StorageEntryTransactionsCancelService>();

        // royalties (baixas no ITS)
        services.AddScoped<RoyaltyWriteOffsCreateService>();
        services.AddScoped<RoyaltyWriteOffsCancelService>();

        // storage addresses
        services.AddScoped<StorageAddressesCreateService>();
        services.AddScoped<StorageAddressesDeleteService>();
        services.AddScoped<StorageAddressesGetService>();
        services.AddScoped<StorageAddressesTotalsService>();
        services.AddScoped<StorageAddressesUpdateService>();
        services.AddScoped<StorageAddressesListOpenedByItemService>();
        services.AddScoped<StorageAddressesGetBalanceService>();
        services.AddScoped<IStorageAddressBalanceReader>(sp =>
            sp.GetRequiredService<StorageAddressesGetBalanceService>());
        services.AddScoped<StorageAddressesCalculationOrchestratorService>();
        services.AddScoped<StorageAddressesDailyBalanceBuilderService>();
        services.AddScoped<StorageAddressesStorageChargeCalculatorService>();
        services.AddScoped<StorageAddressesTechnicalLossCalculatorService>();
        services.AddScoped<StorageAddressesReprocessingService>();
        services.AddScoped<StorageAddressesCloseService>();
        services.AddScoped<StorageAddressesReopenService>();
        services.AddScoped<IStorageAddressesDailyCalculationJob, StorageAddressesDailyCalculationJob>();

        // storage transactions
        services.AddScoped<StorageTransactionsCancelService>();
        services.AddScoped<StorageTransactionsConfirmedService>();
        services.AddScoped<StorageTransactionsConfirmWithTransshipmentService>();
        services.AddScoped<StorageTransactionsCopyService>();
        services.AddScoped<StorageTransactionsCreateService>();
        services.AddScoped<StorageTransactionsGetService>();
        services.AddScoped<StorageTransactionsQualityInspectionsCreateService>();
        services.AddScoped<StorageTransactionsQualityInspectionsDeleteService>();
        services.AddScoped<StorageTransactionsQualityInspectionsGetService>();
        services.AddScoped<StorageTransactionsQualityInspectionsUpdateService>();
        services.AddScoped<StorageTransactionsUpdateService>();
        services.AddScoped<StorageTransactionsReverseService>();
        
        // weighing tickets
        services.AddScoped<IUserPermissions, UserPermissionsService>();
        services.AddScoped<WeighingCaptureValidator>();

        // balanças do usuário
        services.AddScoped<UserTruckScalesGetService>();
        services.AddScoped<UserTruckScalesCreateService>();
        services.AddScoped<UserTruckScalesUpdateService>();
        services.AddScoped<UserTruckScalesDeleteService>();

        // Singleton: o comprovante nasce num request (a captura) e é consumido em outro (a
        // pesagem). Escopo por request perderia o que acabou de emitir.
        services.AddSingleton(new CaptureStore(TimeSpan.FromMinutes(10)));

        services.AddScoped<WeighingTicketsCancelService>();
        services.AddScoped<WeighingTicketsCompletedService>();
        services.AddScoped<WeighingTicketsCreateService>();
        services.AddScoped<WeighingTicketsDeleteService>();
        services.AddScoped<WeighingTicketsFirstWeighingService>();
        services.AddScoped<WeighingTicketsGetService>();
        services.AddScoped<WeighingTicketsQualityInspectionsCreateService>();
        services.AddScoped<WeighingTicketsQualityInspectionsDeleteService>();
        services.AddScoped<WeighingTicketsQualityInspectionsGetService>();
        services.AddScoped<WeighingTicketsQualityInspectionsService>();
        services.AddScoped<WeighingTicketsQualityInspectionsUpdateService>();
        services.AddScoped<WeighingTicketsSecondWeighingService>();
        services.AddScoped<WeighingTicketsUpdateService>();
        services.AddScoped<WeighingTicketsReOpenService>();
        
        //ownership transfers
        services.AddScoped<OwnershipTransfersCreateService>();
        services.AddScoped<OwnershipTransfersUpdateService>();
        services.AddScoped<OwnershipTransfersGetService>();
        services.AddScoped<OwnershipTransfersConfirmService>();
        services.AddScoped<OwnershipTransfersCancelService>();
        services.AddScoped<OwnershipTransfersValidateContractService>();
        services.AddScoped<OwnershipTransfersListStorageAddressesBalanceByProductService>();

        // warehouse reconciliations (GAC-1164)
        services.AddScoped<WarehouseReconciliationReleaseBalanceService>();
        services.AddScoped<WarehouseReconciliationsGuardService>();
        services.AddScoped<WarehouseReconciliationsDescriptionService>();
        services.AddScoped<WarehouseReconciliationsGetService>();
        services.AddScoped<WarehouseReconciliationsCreateService>();
        services.AddScoped<WarehouseReconciliationsUpdateService>();
        services.AddScoped<WarehouseReconciliationsGetBalancePreviewService>();
        services.AddScoped<WarehouseReconciliationsSendApprovalService>();
        services.AddScoped<WarehouseReconciliationsDistributeLossService>();
        services.AddScoped<WarehouseReconciliationsWithdrawApprovalService>();
        services.AddScoped<WarehouseReconciliationsRejectService>();
        services.AddScoped<WarehouseReconciliationsApprovalService>();
        services.AddScoped<WarehouseReconciliationsCancelService>();
        services.AddScoped<WarehouseReconciliationReasonsGetService>();
        services.AddScoped<WarehouseReconciliationReasonsCreateService>();
        services.AddScoped<WarehouseReconciliationReasonsUpdateService>();
        services.AddScoped<WarehouseReconciliationReasonsDeleteService>();
        services.AddScoped<WarehouseReconciliationAttachmentsCreateService>();
        services.AddScoped<WarehouseReconciliationAttachmentsGetService>();
        services.AddScoped<WarehouseReconciliationAttachmentsDeleteService>();
        services.AddScoped<WarehouseReconciliationsListReleasesService>();

        //storage invoices
        services.AddScoped<IStorageInvoiceClosingService,StorageInvoiceClosingService>();
        services.AddScoped<IStorageInvoiceCancellationService,StorageInvoiceCancellationService>();
        services.AddScoped<StorageInvoicesGetService>();

        // financials
        services.AddScoped<FinancialAccountsCreateService>();
        services.AddScoped<FinancialAccountsUpdateService>();
        services.AddScoped<FinancialAccountsGetService>();
        services.AddScoped<FinancialAccountsDeleteService>();
        services.AddScoped<FinancialAccountEntriesCreateService>();
        services.AddScoped<FinancialAccountEntriesDeleteService>();
        services.AddScoped<FinancialAccountTransfersCreateService>();
        services.AddScoped<FinancialAccountTransfersDeleteService>();
        services.AddScoped<FinancialAccountReconciliationsOpenService>();
        services.AddScoped<FinancialAccountsGetMovementsService>();
        services.AddScoped<FinancialAccountReconciliationsSetLinesService>();
        services.AddScoped<FinancialAccountReconciliationsCloseService>();
        services.AddScoped<FinancialAccountReconciliationsReopenService>();
        services.AddScoped<FinancialAccountReconciliationsDeleteService>();
        services.AddScoped<FinancialAccountReconciliationsGetLinesService>();
        services.AddScoped<FinancialDocumentsGetService>();
        services.AddScoped<FinancialDocumentsRecalculateBalanceService>();
        services.AddScoped<FinancialDocumentsGenerateService>();
        services.AddScoped<FinancialDocumentsCancelService>();
        services.AddScoped<FinancialDocumentChangeLogService>();
        services.AddScoped<FinancialDocumentsAdjustProvisionalService>();
        services.AddScoped<FinancialDocumentsGenerateWashoutReceivableService>();
        services.AddScoped<FinancialDocumentsSettleService>();
        services.AddScoped<FinancialDocumentsReverseSettlementService>();
        services.AddScoped<FinancialAdvancesCreateService>();
        services.AddScoped<FinancialDocumentsManualCreateService>();
        services.AddScoped<FinancialDocumentsManualUpdateService>();
        services.AddScoped<FinancialDocumentsManualDeleteService>();
        services.AddScoped<FinancialDocumentsGetTotalsService>();
        services.AddScoped<FinancialDocumentsSetDueDateService>();
        services.AddScoped<FinancialDocumentsGetByContractService>();
        services.AddScoped<FinancialDocumentsGenerateBacklogService>();
        services.AddScoped<FinancialDocumentsGenerateSalesFirmBacklogService>();
        services.AddScoped<FinancialAdvancesRefundService>();
        services.AddScoped<FinancialAdvancesRelinkContractService>();
        services.AddScoped<FinancialDocumentsFirmSyncService>();
        services.AddScoped<FinancialDocumentsOtherPurchaseService>();
        services.AddScoped<FinancialDocumentsSalesFirmSyncService>();
        services.AddScoped<FinancialDocumentsSalesNoContractService>();
        services.AddScoped<FinancialDocumentsTransportService>();
        services.AddScoped<StorageInvoicesBillingGetService>();
        services.AddScoped<FinancialDocumentsComposeService>();
        services.AddScoped<FinancialDocumentsUncomposeService>();
        services.AddScoped<FinancialDocumentsDationService>();
        services.AddScoped<FinancialDocumentsNettingService>();
        services.AddScoped<FinancialDocumentsApplyAdvanceService>();
        services.AddScoped<FinancialDocumentsGetAdvanceCandidatesService>();
        services.AddScoped<FinancialDocumentsGetCompositionService>();
        // O guard é injetado nos dois serviços de cancelamento de CONTRATO, então precisa de
        // registro — ao contrário de FinancialDocumentsSettlementGuardService, que é estático e
        // deliberadamente não registrado.
        services.AddScoped<FinancialDocumentsContractCancellationGuardService>();

        return services;
    }
}