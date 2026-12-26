using System.Data;
using System.Text.Json.Serialization;
using Hangfire;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.OData;
using Microsoft.AspNetCore.OData.Batch;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Application.Jobs;
using SiagroB1.Application.Jobs.Companies;
using SiagroB1.Application.Services.Users;
using SiagroB1.Commons.Time;
using SiagroB1.Commons.Scales;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Interfaces.Notifications;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.ESignature.D4Sign;
using SiagroB1.Infra.Interceptors;
using SiagroB1.Infra.Pdf;
using SiagroB1.Infra.WhatsApp;
using SiagroB1.Web.Security;
using SiagroB1.Security.Authentication;
using SiagroB1.Security.Middlewares;
using SiagroB1.Security.Startup;
using SiagroB1.Security.Services;
using SiagroB1.Web.Extensions;
using SiagroB1.Web.Hooks;
using SiagroB1.Web.ODataConfig;
using SiagroB1.Web.Sockets.TruckScale;
using SiagroB1.Web.Startup;

var builder = WebApplication.CreateBuilder(args);

if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService();
}

builder.Services.AddLocalization();
var supportedCultures = new [] {"en-US", "pt-BR"};
var localizationOptions = new RequestLocalizationOptions()
    .SetDefaultCulture("pt-BR")
    .AddSupportedCultures(supportedCultures)
    .AddSupportedUICultures(supportedCultures);


var modelBuilder = new ODataConventionModelBuilder
{
    Namespace = "SIAGROB1"
};

builder.Services.AddDbContext<CommonDbContext>(options => 
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("SiagroCommon"),
        b =>
        {
            b.MigrationsAssembly("SiagroB1.Migrations");
            b.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
        })
);

builder.Services.AddCompanyContext();

// Singletons de propósito: com o overload (sp, options) o lambda roda a cada ESCOPO, e um `new`
// de interceptor por escopo mudaria o hash das opções e faria o EF montar um service provider
// interno por requisição (ManyServiceProvidersCreatedWarning).
builder.Services.AddSingleton<FinishedContractMutationGuardInterceptor>();
builder.Services.AddSingleton<InactiveBranchGuardInterceptor>();
builder.Services.AddSingleton(new PurchaseFiscalReconciliationCleanupInterceptor(ErpMode.IsStandalone(builder.Configuration)));
builder.Services.AddSingleton(new FiscalCoverageSyncInterceptor(ErpMode.IsStandalone(builder.Configuration)));

// A connection string vem da EMPRESA do escopo (sessão ou job); sem empresa resolvida cai em
// ConnectionStrings:SiagroDB — é o que o `dotnet ef` e o guard de migrations usam.
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
    {
        options.UseSqlServer(
            sp.GetRequiredService<ICompanyContext>().ConnectionString,
            b =>
            {
                b.MigrationsAssembly("SiagroB1.Migrations");
                b.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            });
        options.AddInterceptors(
            sp.GetRequiredService<FinishedContractMutationGuardInterceptor>(),
            sp.GetRequiredService<InactiveBranchGuardInterceptor>(),
            sp.GetRequiredService<PurchaseFiscalReconciliationCleanupInterceptor>(),
            sp.GetRequiredService<FiscalCoverageSyncInterceptor>());
        options.EnableSensitiveDataLogging();
    }
);

builder.Services.AddScoped<IDbConnection>(sp =>
    new SqlConnection(sp.GetRequiredService<ICompanyContext>().ConnectionString));

builder.Services.AddScoped<IUnitOfWork,  UnitOfWork>();
builder.Services.AddScoped<IEmailSender, SiagroB1.Infra.Email.SmtpEmailSender>();
builder.Services.AddScoped<UserService>();

builder.Services.AddHttpContextAccessor();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = "BasicAuthentication";
        options.DefaultScheme = "BasicAuthentication";
    })
    .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>(
        "BasicAuthentication", options => { });

var erp = builder.Configuration["Erp"] ?? "STANDALONE";

switch (erp.ToUpper().Trim())
{ 
    case "SAPB1":
        builder.Services.AddDbContext<SapErpDbContext>(options => 
            options.UseSqlServer(
                builder.Configuration.GetConnectionString("SapDB"),
                sqlOpt => sqlOpt.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
        );
        
        builder.Services.AddDbContext<SapCommonDbContext>(options =>
            options.UseSqlServer(builder.Configuration.GetConnectionString("SapCommon")));
        
        builder.Services.AddSapServices();

        // Espelhamento do cadastro de usuários do SAP: só existe neste modo, porque depende do
        // SapErpDbContext registrado logo acima.
        builder.Services.AddScoped<SapUserSyncService>();
        builder.Services.AddScoped<ISapUserSyncJob, SapUserSyncJob>();

        // Lista de invoices vinculáveis a uma carga (GAC-1226): lê o SAP, então só existe neste modo.
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.SapLinkableInvoicesService>();
        builder.Services.AddScoped<SiagroB1.Application.Services.ShipmentLoads.ShipmentLoadsLinkSapInvoiceService>();
        builder.Services.AddScoped<SiagroB1.Application.Services.ShipmentLoads.ShipmentLoadsUnlinkSapInvoicesService>();

        // Sincronização do cancelamento das invoices vinculadas (GAC-1226): também lê o SAP.
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.SapInvoiceSyncService>();
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.SapIssuanceLookupService>();
        // Nota do esboço pelo OINV.draftKey (R24): segunda fonte da sincronização, do Transmitir e do estorno.
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.SapInvoiceDraftKeyLookup>();
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.ISapInvoiceSyncLock, SiagroB1.Application.Services.SAP.SqlServerSapInvoiceSyncLock>();
        builder.Services.AddScoped<SiagroB1.Application.Jobs.SapInvoiceSyncJob>();
        // Consulta na hora ao SAP e ao add-on antes de faturar a carga, cancelar, encerrar contrato e concluir a conferência
        // (GAC-1226 §8). Os serviços a recebem como opcional: fora deste modo, nada consulta.
        builder.Services.AddScoped<SiagroB1.Application.Interfaces.IFiscalDocumentLiveCheck,
            SiagroB1.Application.Services.FiscalCoverage.SapFiscalDocumentLiveCheck>();

        // Gravação no SAP pela Service Layer (GAC-1226 parte B). Singleton: o B1SLayer exige uma
        // única conexão por empresa/usuário. A guarda de ambiente (CompanyDB = banco do SapDB) é
        // conferida a cada gravação, não na subida: sem senha o app sobe e só a gravação recusa.
        builder.Services.AddSingleton(SiagroB1.Infra.Sap.SapServiceLayerOptions.From(builder.Configuration));
        builder.Services.AddSingleton<SiagroB1.Domain.Interfaces.ISapServiceLayerClient, SiagroB1.Infra.Sap.B1SLayerServiceLayerClient>();

        // Esboço da nota de saída no SAP ao faturar (GAC-1226 parte B). O registro de pedidos grava por escopo
        // próprio (sobrevive ao rollback do faturamento), repetindo a empresa do escopo corrente.
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.SapDocumentRequestLog>();

        // Limpeza dos esboços órfãos no SAP: a sincronização a chama no fim de cada rodada (a sincronização recebe a
        // Service Layer e o registro de pedidos pelos parâmetros opcionais do construtor, registrados aqui).
        builder.Services.AddScoped<SiagroB1.Application.Services.SAP.SapDraftOrphanCleaner>();
        builder.Services.AddScoped<SiagroB1.Application.Services.SalesInvoices.ISalesInvoiceErpDraft,
            SiagroB1.Application.Services.SAP.SapSalesInvoiceDraftService>();

        // "Transmitir NF-e" em SAPB1: efetiva o esboço em nota no SAP; o add-on fiscal do SAP transmite à SEFAZ. E o
        // "Informar Nota Fiscal" da devolução: a nota do cliente vira nota de crédito no SAP pelo mesmo núcleo.
        builder.Services.AddSapSalesReturnTaxDocument();

        // Confirmar o Documento de Entrada acompanhado lança a nota do fornecedor no SAP (GAC-1226 fatia 3).
        builder.Services.AddSapPurchaseInvoiceDocument();

        // Add-on fiscal do cliente (chave de acesso e status da NF-e das invoices do SAP): TaxPlusApi, InvOne ou nenhum.
        builder.Services.AddSapFiscalAddon(builder.Configuration);
        break;
    
    case "STANDALONE":
        
        builder.Services.AddStandAloneServices();
        builder.Services.AddScoped<SiagroB1.Domain.Interfaces.ISapFiscalDocumentSource,
            SiagroB1.Application.Services.SAP.NullSapFiscalDocumentSource>();
        break;
    
    default:
        throw new DefaultException("ERP não suportado. Verifique a configuração no appsettings.json");
}

builder.Services.AddApplicationServices();
if (SiagroB1.Infra.MarketModule.IsEnabled(builder.Configuration))
    builder.Services.AddHostedService<SiagroB1.Web.Market.CmaStreamingHostedService>();

// Storage na COMMON: a fila é do deploy, não de uma empresa. O filtro entrega a empresa dos
// argumentos ao escopo de cada job.
builder.Services.AddHangfire(config => config
    .UseSqlServerStorage(builder.Configuration.GetConnectionString("SiagroCommon"))
    .UseFilter(new CompanyJobFilter()));

builder.Services.AddHangfireServer(options => options.Queues = ["default"]);

// Fila dedicada com UM worker: envio de WhatsApp em rajada é o que faz um provedor
// não-oficial banir o número da empresa. Serializar os envios é a contenção principal.
builder.Services.AddHangfireServer(options =>
{
    options.Queues = [ContractNotificationDispatchJob.QueueName];
    options.WorkerCount = 1;
});

// E-mail da NF-e: um worker, para não abrir várias conexões SMTP de uma vez (provedor bloqueia rajada).
builder.Services.AddHangfireServer(options =>
{
    options.Queues = [NfeEmailDispatchJob.QueueName];
    options.WorkerCount = 1;
});

// CT-e em lote (transmissão/averbação): um worker, um CT-e por vez, para não abrir rajada na SEFAZ nem na AT&M.
builder.Services.AddHangfireServer(options =>
{
    options.Queues = [CteBatchJob.QueueName];
    options.WorkerCount = 1;
});

// EFD-Reinf: um worker, consultas de lote em série (a Receita limita rajada por certificado).
builder.Services.AddHangfireServer(options =>
{
    options.Queues = [SiagroB1.Application.Jobs.Reinf.ReinfBatchQueryJob.QueueName];
    options.WorkerCount = 1;
});

// DANFE do e-mail: rota interna do Reports (Reports:InternalBaseUrl / Reports:InternalApiKey).
builder.Services.AddHttpClient<IDanfeProvider, SiagroB1.Infra.Reports.HttpDanfeProvider>(client =>
    client.Timeout = TimeSpan.FromSeconds(60));

// Primeiro HttpClient do solution. Instância e token do PlugZapi vão no PATH da URL, montados
// a cada requisição pelo sender — por isso só o BaseAddress fica aqui.
//
// RemoveAllLoggers: os handlers de log do HttpClientFactory escrevem "Start processing HTTP
// request {HttpMethod} {Uri}" em Information, sob a categoria System.Net.Http.HttpClient.*, que
// nenhum appsettings filtra. A URL do PlugZapi carrega instância e token, então cada envio
// gravaria a credencial no log. Filtrar por nível não bastaria: a URI continuaria no ESCOPO
// de log criado por esses mesmos handlers.
builder.Services.AddHttpClient<IWhatsAppSender, PlugZapiWhatsAppSender>(client =>
{
    var baseUrl = builder.Configuration["Notifications:WhatsApp:BaseUrl"]
                  ?? "https://api.plugzapi.com.br";

    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(20);
}).RemoveAllLoggers();

// Assinatura eletrônica. HttpClient tipado como o do WhatsApp; credenciais são lidas a cada
// chamada pelo provider, por isso só o endereço e o timeout ficam aqui.
//
// RemoveAllLoggers pelo mesmo motivo do WhatsApp, e aqui o estrago é maior: tokenAPI e cryptKey
// vão na QUERY (é assim que a API do D4Sign funciona) e dão acesso total ao cofre de assinaturas
// da empresa — ler, baixar e cancelar qualquer contrato já assinado.
builder.Services.AddHttpClient<IESignatureProvider, D4SignProvider>(client =>
{
    var baseUrl = builder.Configuration["Signature:D4Sign:BaseUrl"]
                  ?? "https://sandbox.d4sign.com.br/api/v1";

    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
}).RemoveAllLoggers();

// PDF das minutas por Chromium headless. Singleton: um browser por processo, páginas por render.
builder.Services.AddSingleton<IHtmlToPdfRenderer, ChromiumHtmlToPdfRenderer>();

modelBuilder.ConfigureODataEntities();

builder.Services.AddControllers().AddOData(options =>
{
    options.EnableQueryFeatures(null);
    options.AddRouteComponents("odata", modelBuilder.GetEdmModel(), new DefaultODataBatchHandler());
})
.AddJsonOptions(options =>
{
    options.JsonSerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
    options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Antes de qualquer job ou requisição: com migration pendente o Web se recusa a subir. O `dotnet ef`
// encerra o host dentro do Build(), então isto não trava o próprio `database update`.
// Ordem importa: a COMMON primeiro (o bootstrap precisa das colunas novas dela), depois o bootstrap
// cadastra a empresa padrão, e só então há como saber QUAIS bancos de negócio verificar.
await PendingMigrationsGuard.EnsureNoPendingCommonMigrationsAsync(app);
await CompanyBootstrap.RunAsync(app.Services);
await PendingMigrationsGuard.EnsureNoPendingCompanyMigrationsAsync(app);

app.UseRequestLocalization(localizationOptions);

app.UseODataBatching();
app.UseRouting();

app.Use(async (context, next) =>
{
    var contentType = context.Request.ContentType;
    if (contentType != null && contentType.Contains("IEEE754Compatible"))
    {
        context.Request.ContentType = "application/json";
    }
    await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.UseDeveloperExceptionPage();
}

app.UseWebSockets();
app.MapTruckScaleWebSocket();
app.MapD4SignWebhook();

app.UseCookieAuth();
app.UseAuthentication();
app.UseAuthorization();

// DEPOIS de UseAuthorization, de propósito: o dashboard estava registrado antes de
// UseAuthentication, então qualquer filtro de autorização leria um User vazio e não protegeria
// nada. Os argumentos dos jobs de notificação são só a empresa (código) e o Guid da outbox —
// telefone e texto da mensagem nunca aparecem aqui. Mantenha essa invariante.
app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [new HangfireDashboardAuthorizationFilter()],
});

app.UseRouting()
    .UseEndpoints(endpoints => endpoints
        .MapControllers()
        .WithOpenApi()
    );

RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
    "storage-daily-calculation-job",
    runner => runner.RunForAllCompaniesAsync(CompanyScopedJobRunner.StorageDailyCalculation, CancellationToken.None),
    "0 1 * * *");

// O varredor é o mecanismo de ENTREGA das notificações, não uma rede de segurança: enfileirar
// direto no serviço de mutação faria o worker poder ler a outbox antes do COMMIT da transação
// de negócio, não achar a linha e desistir em silêncio.
RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
    "contract-notification-sweep",
    runner => runner.RunForAllCompaniesWithoutRetryAsync(CompanyScopedJobRunner.ContractNotificationSweep, CancellationToken.None),
    Cron.Minutely());

// Fechamento diário das cotações: 18h de Brasília, dias úteis, só com o módulo Mercado contratado.
if (MarketModule.IsEnabled(app.Configuration))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        "market-daily-close-job",
        runner => runner.RunForAllCompaniesWithoutRetryAsync(CompanyScopedJobRunner.MarketDailyClose, CancellationToken.None),
        SiagroB1.Application.Jobs.MarketDailyCloseJob.Cron,
        new RecurringJobOptions { TimeZone = SaoPauloTime.Zone });

    // Alerta de limite de exposição: a cada 15 min, 8h–19h de Brasília, dias úteis (um aviso por limite por dia).
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        "market-limit-alert-job",
        runner => runner.RunForAllCompaniesWithoutRetryAsync(CompanyScopedJobRunner.MarketLimitAlert, CancellationToken.None),
        SiagroB1.Application.Jobs.MarketLimitAlertJob.Cron,
        new RecurringJobOptions { TimeZone = SaoPauloTime.Zone });
}
else
{
    RecurringJob.RemoveIfExists("market-daily-close-job");
    RecurringJob.RemoveIfExists("market-limit-alert-job");
}

// E-mail da NF-e própria: só STANDALONE (em SAPB1 a NF-e é do SAP).
if (ErpMode.IsStandalone(app.Configuration))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        CompanyScopedJobRunner.NfeEmailSweep,
        runner => runner.RunForAllCompaniesWithoutRetryAsync(CompanyScopedJobRunner.NfeEmailSweep, CancellationToken.None),
        Cron.Minutely());
}
else
{
    RecurringJob.RemoveIfExists(CompanyScopedJobRunner.NfeEmailSweep);
}

// Consulta de DF-e destinados à filial: os horários são do usuário, o job só verifica a cada 5 minutos o que venceu.
if (ErpMode.IsStandalone(app.Configuration))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        CompanyScopedJobRunner.ReceivedDfeSync,
        runner => runner.RunReceivedDfeSyncAsync(CompanyScopedJobRunner.ReceivedDfeSync, CancellationToken.None),
        ReceivedDfeSyncJob.CronExpression);
}
else
{
    RecurringJob.RemoveIfExists(CompanyScopedJobRunner.ReceivedDfeSync);
}

// EFD-Reinf: consulta dos lotes enviados ainda sem retorno, só STANDALONE, na fila própria.
if (ErpMode.IsStandalone(app.Configuration))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        CompanyScopedJobRunner.ReinfBatchQuery,
        SiagroB1.Application.Jobs.Reinf.ReinfBatchQueryJob.QueueName,
        runner => runner.RunForAllCompaniesWithoutRetryAsync(CompanyScopedJobRunner.ReinfBatchQuery, CancellationToken.None),
        SiagroB1.Application.Jobs.Reinf.ReinfBatchQueryJob.CronExpression);
}
else
{
    RecurringJob.RemoveIfExists(CompanyScopedJobRunner.ReinfBatchQuery);
}

// Em modo SAPB1 o cadastro de usuários é mantido no SAP. A varredura é o único caminho que
// enxerga quem sumiu do OUSR - o provisionamento no login só vê quem está entrando.
if (string.Equals(erp.Trim(), "SAPB1", StringComparison.OrdinalIgnoreCase))
{
    RecurringJob.AddOrUpdate<ISapUserSyncJob>(
        "sap-user-sync",
        job => job.ExecuteAsync(CancellationToken.None),
        "*/15 * * * *");
}
else
{
    // Trocar o modo de integração não pode deixar um job órfão tentando ler um banco do SAP
    // que não está mais configurado.
    RecurringJob.RemoveIfExists("sap-user-sync");
}

// GAC-1226: a cada minuto o Hangfire chama o runner; o serviço de cada empresa só executa quando o intervalo
// configurado na tela "Integração SAP" venceu. Só SAPB1 (depende do SapErpDbContext).
if (ErpMode.IsSapB1(app.Configuration))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        CompanyScopedJobRunner.SapInvoiceSync,
        runner => runner.RunForAllCompaniesNonOverlappingAsync(CompanyScopedJobRunner.SapInvoiceSync, CancellationToken.None),
        SiagroB1.Application.Jobs.SapInvoiceSyncJob.CronExpression);
}
else
{
    RecurringJob.RemoveIfExists(CompanyScopedJobRunner.SapInvoiceSync);
}

// GAC-1226: cópia das NF-e recebidas do add-on fiscal, a cada 10 minutos. Só SAPB1; o serviço não faz nada com a
// cobertura de compra desligada, sem a conexão do add-on ou fora da empresa padrão do deploy.
if (ErpMode.IsSapB1(app.Configuration))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        CompanyScopedJobRunner.SapReceivedDocumentsSync,
        runner => runner.RunSapReceivedDocumentsSyncAsync(CompanyScopedJobRunner.SapReceivedDocumentsSync, CancellationToken.None),
        SiagroB1.Application.Jobs.SapReceivedDocumentSyncJob.CronExpression);
}
else
{
    RecurringJob.RemoveIfExists(CompanyScopedJobRunner.SapReceivedDocumentsSync);
}

// Rede de segurança do webhook do D4Sign — só faz sentido rodar com a assinatura habilitada.
if (app.Configuration.GetValue("Signature:Enabled", false))
{
    RecurringJob.AddOrUpdate<CompanyScopedJobRunner>(
        ContractDraftsReconcileJob.RecurringJobId,
        runner => runner.RunForAllCompaniesWithoutRetryAsync(CompanyScopedJobRunner.ContractDraftsReconcile, CancellationToken.None),
        ContractDraftsReconcileJob.CronExpression);
}
else
{
    // Desligar a assinatura não pode deixar job órfão chamando um provedor não configurado.
    RecurringJob.RemoveIfExists(ContractDraftsReconcileJob.RecurringJobId);
}

WarnIfTruckScaleChannelIsUnauthenticated(app);
WarnIfContractDraftPdfIsUnavailable(app);
WarnIfD4SignWebhookIsUnprotected(app);

await app.RunAsync();

/// <summary>
/// Avisa, no boot, que o canal WebSocket da balança aceita qualquer um.
///
/// Sem isto o problema é invisível: tudo funciona igual. Só que, com o caminho publicado pelo
/// Gateway, quem descobrir o código de uma balança recebe a configuração do indicador e passa a
/// injetar peso no LiveReadingStore - que é de onde `POST /scales/{code}/capture` emite o
/// comprovante. Peso forjado vira romaneio, exatamente o que o comprovante existe para impedir.
///
/// Continua liberado por padrão para não quebrar as instalações que seguem só em rede interna.
/// </summary>
static void WarnIfTruckScaleChannelIsUnauthenticated(WebApplication app)
{
    if (!string.IsNullOrWhiteSpace(app.Configuration[ScaleClientAuth.ConfigurationKey]))
        return;

    app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("TruckScaleWebSocket")
        .LogWarning(
            "CANAL DA BALANÇA SEM AUTENTICAÇÃO ({ConfigurationKey} não configurada). Qualquer um " +
            "que alcance /ws/truck-scale pode ler a configuração do indicador e injetar peso.",
            ScaleClientAuth.ConfigurationKey);
}

/// <summary>
/// Avisa, no boot, que o PDF de minutas vai falhar: sem Chromium configurado nem baixado, o primeiro
/// download de minuta dispara um download de ~150 MB (ou falha sem internet). Não derruba o serviço —
/// o resto do sistema não depende disso.
/// </summary>
static void WarnIfContractDraftPdfIsUnavailable(WebApplication app)
{
    if (ChromiumHtmlToPdfRenderer.IsAvailable(app.Configuration))
        return;

    app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("ContractDraftPdf")
        .LogWarning(
            "CHROMIUM NÃO ENCONTRADO para PDF de minutas ({Key} vazio ou inválido). O primeiro PDF " +
            "vai tentar baixar o Chromium para {Path}; sem internet, falha.",
            ChromiumHtmlToPdfRenderer.ChromiumPathKey, Path.Combine(AppContext.BaseDirectory, "chromium"));
}

/// <summary>
/// Avisa que o webhook do D4Sign vai recusar tudo. Sem segredo configurado o endpoint é
/// fail-closed (401), então o estado das minutas só avança pelo job de reconciliação — que
/// roda a cada 30 min. Não derruba o serviço.
/// </summary>
static void WarnIfD4SignWebhookIsUnprotected(WebApplication app)
{
    if (!app.Configuration.GetValue("Signature:Enabled", false))
        return;
    if (!string.IsNullOrWhiteSpace(app.Configuration[D4SignWebhookEndpoint.SecretKey]))
        return;

    app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("D4SignWebhook")
        .LogWarning(
            "WEBHOOK DO D4SIGN SEM SEGREDO ({Key} vazia) com assinatura habilitada. O endpoint " +
            "recusa tudo com 401; as minutas só avançam pela reconciliação a cada 30 minutos.",
            D4SignWebhookEndpoint.SecretKey);
}
