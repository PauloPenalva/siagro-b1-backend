using Hangfire;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;

namespace SiagroB1.Application.Jobs;

/// <summary>
/// Copia, a cada 10 minutos, as NF-e recebidas do add-on fiscal do SAP para a caixa do Siagro (GAC-1226). Sem retry do
/// Hangfire: a próxima execução já é a retentativa. Agendado apenas em <c>Erp = SAPB1</c>.
/// </summary>
[AutomaticRetry(Attempts = 0)]
public class SapReceivedDocumentSyncJob(SapReceivedDocumentSyncService service)
{
    public const string CronExpression = "*/10 * * * *";

    public Task ExecuteAsync(CancellationToken ct = default) => service.ExecuteAsync(ct);
}
