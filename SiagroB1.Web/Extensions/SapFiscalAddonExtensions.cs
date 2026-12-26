using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;

namespace SiagroB1.Web.Extensions;

public static class SapFiscalAddonExtensions
{
    /// <summary>
    /// Registra a fonte fiscal do SAPB1 conforme <c>SAPB1:FiscalAddon</c>: <c>TaxPlusApi</c> (API HTTP, por lote),
    /// <c>InvOne</c> (banco do add-on, exige a connection string <c>SapFiscalAddonDB</c>) ou, nos demais casos, a fonte nula.
    /// </summary>
    public static IServiceCollection AddSapFiscalAddon(this IServiceCollection services, IConfiguration configuration)
    {
        var addon = configuration["SAPB1:FiscalAddon"]?.Trim();

        if (string.Equals(addon, "TaxPlusApi", StringComparison.OrdinalIgnoreCase))
        {
            var options = TaxPlusApiOptions.From(configuration);
            var missing = options.MissingKeys();
            if (missing.Count > 0)
                throw new DefaultException($"A API do TaxPlus não está configurada. Falta preencher: {string.Join(", ", missing)}.");

            // Guarda de ambiente (a mesma comparação da Service Layer): a API responde pelo banco da URL (CompanyDB) e o
            // Siagro lê as notas do SapDB. Bancos diferentes = notas de um ambiente consultadas e canceladas no outro.
            var sapDatabase = SapServiceLayerOptions.From(configuration).SapDatabase;
            if (string.IsNullOrWhiteSpace(sapDatabase))
                throw new DefaultException(
                    "Não foi possível conferir o ambiente da API do TaxPlus: ConnectionStrings:SapDB não informa o banco.");
            if (!string.Equals(options.CompanyDb, sapDatabase, StringComparison.OrdinalIgnoreCase))
                throw new DefaultException(
                    $"O banco da API do TaxPlus (SAPB1:CompanyDB = {options.CompanyDb}) é diferente do banco que o SiagroB1 lê "
                    + $"(ConnectionStrings:SapDB = {sapDatabase}).");

            services.AddSingleton(options);
            // O próprio cliente aplica o timeout de 30 s por chamada; o padrão do HttpClient (100 s) não o atrapalha.
            services.AddHttpClient<ITaxPlusApiClient, TaxPlusApiClient>();
            services.AddSingleton<TaxPlusBatchResolver>();
            services.AddScoped<TaxPlusInvoiceProbeBuilder>();
            // Documento -> lote resolvido: o mesmo para XML/DANFE e para o cancelamento.
            services.AddScoped<TaxPlusSalesInvoiceLocator>();
            services.AddScoped<ISapFiscalDocumentSource, TaxPlusApiFiscalDocumentSource>();
            services.AddScoped<SapSalesInvoiceFiscalFilesService>();
            services.AddScoped<SapPurchaseInvoiceFiscalFilesService>();
            // Cancelamento pelo Siagro (pede ao TaxPlus, depois cancela a nota no SAP). Também pela classe (sem estado):
            // a rotina e o "Atualizar situação" o resolvem como opcional, pois só existe neste modo.
            services.AddScoped<ISalesInvoiceNfeCanceller, SapSalesInvoiceCancelService>();
            services.AddScoped<SapSalesInvoiceCancelService>();
            // Fatia 4: o mesmo para a contra-nota emitida pelo SAP (TaxPlus, depois PurchaseInvoices(n)/Cancel).
            services.AddScoped<IPurchaseInvoiceNfeCanceller, SapPurchaseInvoiceCancelService>();
            services.AddScoped<SapPurchaseInvoiceCancelService>();
        }
        else if (string.Equals(addon, "InvOne", StringComparison.OrdinalIgnoreCase)
                 && !string.IsNullOrWhiteSpace(configuration.GetConnectionString("SapFiscalAddonDB")))
        {
            services.AddDbContext<InvOneDbContext>(o =>
                o.UseSqlServer(configuration.GetConnectionString("SapFiscalAddonDB")));
            services.AddScoped<ISapFiscalDocumentSource, InvOneFiscalDocumentSource>();
            services.AddScoped<ISalesInvoiceNfeCanceller, UnavailableSalesInvoiceNfeCanceller>();
            services.AddScoped<IPurchaseInvoiceNfeCanceller, UnavailablePurchaseInvoiceNfeCanceller>();
        }
        else
        {
            services.AddScoped<ISapFiscalDocumentSource, NullSapFiscalDocumentSource>();
            services.AddScoped<ISalesInvoiceNfeCanceller, UnavailableSalesInvoiceNfeCanceller>();
            services.AddScoped<IPurchaseInvoiceNfeCanceller, UnavailablePurchaseInvoiceNfeCanceller>();
        }

        // NF-e recebidas no banco do add-on (GAC-1226): não depende de SAPB1:FiscalAddon — a Yokotobi usa TaxPlusApi e lê
        // a caixa do banco do add-on mesmo assim.
        var addonConnection = configuration.GetConnectionString("SapFiscalAddonDB");
        if (!string.IsNullOrWhiteSpace(addonConnection))
            services.AddScoped<ISapReceivedDocumentSource>(sp => new SapAddonFailureTranslatingSource(
                new SapAddonReceivedDocumentSource(addonConnection),
                sp.GetRequiredService<ILogger<SapAddonFailureTranslatingSource>>()));
        else
            services.AddScoped<ISapReceivedDocumentSource, UnavailableSapReceivedDocumentSource>();

        return services;
    }
}
