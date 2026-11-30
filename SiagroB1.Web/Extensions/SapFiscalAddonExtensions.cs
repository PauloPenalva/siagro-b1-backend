using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.SAP;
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

            services.AddSingleton(options);
            // O próprio cliente aplica o timeout de 30 s por chamada; o padrão do HttpClient (100 s) não o atrapalha.
            services.AddHttpClient<ITaxPlusApiClient, TaxPlusApiClient>();
            services.AddSingleton<TaxPlusBatchResolver>();
            services.AddScoped<TaxPlusInvoiceProbeBuilder>();
            services.AddScoped<ISapFiscalDocumentSource, TaxPlusApiFiscalDocumentSource>();
            services.AddScoped<SapSalesInvoiceFiscalFilesService>();
            // Cancelamento pelo Siagro (pede ao TaxPlus, depois cancela a nota no SAP). Também pela classe (sem estado):
            // a rotina e o "Atualizar situação" o resolvem como opcional, pois só existe neste modo.
            services.AddScoped<ISalesInvoiceNfeCanceller, SapSalesInvoiceCancelService>();
            services.AddScoped<SapSalesInvoiceCancelService>();
        }
        else if (string.Equals(addon, "InvOne", StringComparison.OrdinalIgnoreCase)
                 && !string.IsNullOrWhiteSpace(configuration.GetConnectionString("SapFiscalAddonDB")))
        {
            services.AddDbContext<InvOneDbContext>(o =>
                o.UseSqlServer(configuration.GetConnectionString("SapFiscalAddonDB")));
            services.AddScoped<ISapFiscalDocumentSource, InvOneFiscalDocumentSource>();
            services.AddScoped<ISalesInvoiceNfeCanceller, UnavailableSalesInvoiceNfeCanceller>();
        }
        else
        {
            services.AddScoped<ISapFiscalDocumentSource, NullSapFiscalDocumentSource>();
            services.AddScoped<ISalesInvoiceNfeCanceller, UnavailableSalesInvoiceNfeCanceller>();
        }

        return services;
    }
}
