using System.ComponentModel;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Interfaces.Notifications;
using SiagroB1.Infra.Companies;

namespace SiagroB1.Application.Jobs.Companies;

/// <summary>
/// Executa um job recorrente uma vez POR EMPRESA, cada vez num escopo novo com a empresa definida
/// (explícita no escopo e ambiente, para escopos aninhados como os do ContractDraftsReconcileJob).
/// Chave string em vez de método genérico: o painel do Hangfire mostra o nome legível e não depende
/// da serialização de genéricos.
/// </summary>
public sealed class CompanyScopedJobRunner(
    ICompanyCatalog catalog,
    IServiceScopeFactory scopeFactory,
    ILogger<CompanyScopedJobRunner> logger)
{
    public const string StorageDailyCalculation = "storage-daily-calculation";
    public const string ContractNotificationSweep = "contract-notification-sweep";
    public const string ContractDraftsReconcile = "contract-drafts-reconcile";
    public const string NfeEmailSweep = "nfe-email-sweep";
    public const string ReceivedDfeSync = "received-dfe-sync";
    public const string ReinfBatchQuery = "reinf-batch-query";
    public const string MarketDailyClose = "market-daily-close";
    public const string MarketLimitAlert = "market-limit-alert";
    public const string SapInvoiceSync = "sap-invoice-sync";
    public const string SapReceivedDocumentsSync = "sap-received-documents-sync";

    private static readonly IReadOnlyDictionary<string, Func<IServiceProvider, CancellationToken, Task>> Jobs =
        new Dictionary<string, Func<IServiceProvider, CancellationToken, Task>>
        {
            [StorageDailyCalculation] = (sp, ct) => sp.GetRequiredService<IStorageAddressesDailyCalculationJob>().ExecuteAsync(null, ct),
            [ContractNotificationSweep] = (sp, ct) => sp.GetRequiredService<IContractNotificationSweepJob>().ExecuteAsync(ct),
            [ContractDraftsReconcile] = (sp, ct) => sp.GetRequiredService<ContractDraftsReconcileJob>().ExecuteAsync(ct),
            [NfeEmailSweep] = (sp, ct) => sp.GetRequiredService<NfeEmailSweepJob>().ExecuteAsync(ct),
            [ReceivedDfeSync] = (sp, ct) => sp.GetRequiredService<ReceivedDfeSyncJob>().ExecuteAsync(ct),
            [ReinfBatchQuery] = (sp, ct) => sp.GetRequiredService<SiagroB1.Application.Jobs.Reinf.ReinfBatchQueryJob>().ExecuteAsync(ct),
            [MarketDailyClose] = (sp, ct) => sp.GetRequiredService<MarketDailyCloseJob>().ExecuteAsync(ct),
            [MarketLimitAlert] = (sp, ct) => sp.GetRequiredService<MarketLimitAlertJob>().ExecuteAsync(ct),
            [SapInvoiceSync] = (sp, ct) => sp.GetRequiredService<SapInvoiceSyncJob>().ExecuteAsync(ct),
            [SapReceivedDocumentsSync] = (sp, ct) => sp.GetRequiredService<SapReceivedDocumentSyncJob>().ExecuteAsync(ct),
        };

    /// <summary>
    /// Mesma execução, sem retry do Hangfire: para os jobs que já rodam a cada minuto/30 min, a
    /// próxima execução É a retentativa — com retry, uma empresa fora do ar multiplicaria as
    /// execuções das demais. O método é separado porque o Hangfire lê os atributos do MÉTODO invocado.
    /// </summary>
    [AutomaticRetry(Attempts = 0)]
    [DisplayName("{0} (todas as empresas)")]
    public Task RunForAllCompaniesWithoutRetryAsync(string jobKey, CancellationToken ct) => RunForAllCompaniesAsync(jobKey, ct);

    /// <summary>
    /// DF-e: sem retry e nunca duas execuções ao mesmo tempo (uma execução lenta não pode se sobrepor à seguinte
    /// e mandar o mesmo NSU à SEFAZ). A trava por filial no serviço cobre o clique manual.
    /// </summary>
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    [DisplayName("{0} (todas as empresas)")]
    public Task RunReceivedDfeSyncAsync(string jobKey, CancellationToken ct) => RunForAllCompaniesAsync(jobKey, ct);

    /// <summary>
    /// Sem retry e nunca duas execuções ao mesmo tempo: o job roda a cada minuto e uma sincronização lenta
    /// (SAP devagar) não pode se sobrepor à seguinte. A espera é curta de propósito: a próxima execução
    /// já é a retentativa e não vale prender um worker do Hangfire.
    /// </summary>
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 5)]
    [DisplayName("{0} (todas as empresas)")]
    public Task RunForAllCompaniesNonOverlappingAsync(string jobKey, CancellationToken ct) => RunForAllCompaniesAsync(jobKey, ct);

    /// <summary>
    /// NF-e recebidas do add-on fiscal (GAC-1226): sem retry e sem sobreposição. Método próprio porque a trava do Hangfire é
    /// por método: em <see cref="RunForAllCompaniesNonOverlappingAsync"/> ela disputaria com a sincronização de cada minuto.
    /// </summary>
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 5)]
    [DisplayName("{0} (todas as empresas)")]
    public Task RunSapReceivedDocumentsSyncAsync(string jobKey, CancellationToken ct) => RunForAllCompaniesAsync(jobKey, ct);

    [DisplayName("{0} (todas as empresas)")]
    public async Task RunForAllCompaniesAsync(string jobKey, CancellationToken ct)
    {
        if (!Jobs.TryGetValue(jobKey, out var run))
            throw new ArgumentOutOfRangeException(nameof(jobKey), jobKey, "Job desconhecido para o runner por empresa.");

        var failures = new List<(string Company, Exception Error)>();

        foreach (var company in await catalog.GetAllAsync(ct))
        {
            try
            {
                using var _ = CompanyAmbient.Use(company.Code);
                using var scope = scopeFactory.CreateScope();
                scope.ServiceProvider.GetRequiredService<ICompanyContext>().Set(company);

                await run(scope.ServiceProvider, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Uma empresa com problema não pode parar as outras — mas o job termina falho.
                logger.LogError(e, "Job {Job} falhou na empresa {Company}", jobKey, company.Code);
                failures.Add((company.Code, e));
            }
        }

        if (failures.Count > 0)
            throw new AggregateException(
                $"Job {jobKey} falhou em {failures.Count} empresa(s): {string.Join(", ", failures.Select(f => $"{f.Company}: {f.Error.Message}"))}", failures.Select(f => f.Error));
    }
}
