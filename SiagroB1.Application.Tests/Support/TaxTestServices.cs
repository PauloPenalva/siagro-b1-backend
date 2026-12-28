using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.Support;

/// <summary>Configuração mínima com a chave <c>Erp</c>, para exercitar a regra de ativação.</summary>
public static class TaxTestServices
{
    public static IConfiguration Config(string? erp) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = erp })
            .Build();

    public static TaxCalculationGate Gate(IUnitOfWork db, string? erp) => new(db, Config(erp));

    /// <summary>Portão de emissão de NF-e (empresa padrão = a do contexto, para o SAPB1 valer).</summary>
    public static NfeIssuanceGate IssuanceGate(IUnitOfWork db, string? erp) =>
        new(db, Config(erp), new FakeCompanyContext("0001"), new FakeCompanyCatalog { DefaultCompanyCode = "0001" });

    public static SalesInvoicesTaxApplyService Apply(
        UnitOfWork db, IBusinessPartnerService partners, string? erp = "STANDALONE", bool withIssuanceGate = false) =>
        new(db, Gate(db, erp), new UsageService(db, NullLogger<UsageService>.Instance), partners,
            new IbsCbsRatesService(db), withIssuanceGate ? IssuanceGate(db, erp) : null);

    /// <summary>Regra sempre inativa (modo SAPB1) — para os testes antigos, que não exercitam a tributação.</summary>
    public static SalesInvoicesTaxApplyService InactiveApply(UnitOfWork db) =>
        Apply(db, new FakeBusinessPartnerService(), "SAPB1");

    /// <summary>Complemento fiscal do contrato aplicado no faturamento (spec 2026-10-07 §4.2).</summary>
    public static SalesInvoicesFiscalComplementApplier FiscalComplement(UnitOfWork db, string? erp = "STANDALONE") =>
        new(db, IssuanceGate(db, erp));

    /// <summary>Complemento fiscal sempre inativo (modo SAPB1) — para os testes que não exercitam o complemento.</summary>
    public static SalesInvoicesFiscalComplementApplier InactiveFiscalComplement(UnitOfWork db) =>
        FiscalComplement(db, "SAPB1");

    public static PurchaseInvoicesTaxApplyService PurchaseApply(
        UnitOfWork db, IBusinessPartnerService partners, string? erp = "STANDALONE") =>
        new(db, Gate(db, erp), new UsageService(db, NullLogger<UsageService>.Instance), partners,
            new IbsCbsRatesService(db), new RuralContributionRatesService(db));

    /// <summary>Regra sempre inativa (modo SAPB1) — para os testes antigos da entrada, que não exercitam a tributação.</summary>
    public static PurchaseInvoicesTaxApplyService InactivePurchaseApply(UnitOfWork db) =>
        PurchaseApply(db, new FakeBusinessPartnerService(), "SAPB1");

    /// <summary>Confirmação do documento de entrada com a SEFAZ simulada (consulta da NF-e do fornecedor).</summary>
    public static PurchaseInvoicesConfirmService PurchaseConfirm(
        UnitOfWork db, string? erp = "STANDALONE", IBusinessPartnerService? partners = null, FakeNfeSefazClient? sefaz = null,
        FakeDocNumberSequenceService? firmNumbers = null,
        Services.Accounting.AccountingAssignmentGuard? dimensionGuard = null,
        Services.Accounting.Postings.IAccountingPostingService? accounting = null,
        IPurchaseInvoiceErpDocument? erpDocument = null, IUnitOfWork? confirmDb = null, NfeIssuanceGate? issuanceGate = null,
        Services.PurchaseFutureDelivery.PurchaseFutureDeliveryRules? futureDelivery = null)
    {
        sefaz ??= new FakeNfeSefazClient();
        firmNumbers ??= new FakeDocNumberSequenceService();
        var config = NfeTestSeed.Config(erp);

        // erpDocument: a nota no ERP (GAC-1226 fatia 3); o parâmetro "erp" já era o modo. confirmDb: a unidade de trabalho
        // do próprio Confirmar (ex.: uma que conta as transações), sobre o mesmo contexto de db.
        return new PurchaseInvoicesConfirmService(confirmDb ?? db, new TaxCalculationGate(db, config), partners ?? new FakeBusinessPartnerService(),
            new SupplierNfeAuthorizationService(db, new BranchNfeSettingsService(db, new NfeOptions(config), sefaz), sefaz),
            FinancialDocumentTestServices.FirmSync(db, firmNumbers, erp ?? "STANDALONE"),
            FinancialDocumentTestServices.OtherPurchase(db, firmNumbers, erp ?? "STANDALONE", partners ?? new FakeBusinessPartnerService()),
            PurchaseApply(db, partners ?? new FakeBusinessPartnerService(), erp ?? "STANDALONE"),
            dimensionGuard: dimensionGuard, accounting: accounting, erp: erpDocument, issuanceGate: issuanceGate,
            futureDelivery: futureDelivery);
    }
}
