using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// "Dispensar" o aviso fiscal da carga (GAC-1226 §8): a faixa sai da tela e o texto fica no log de alterações. Sem aviso,
/// nada a fazer. Dispensar não libera o faturamento: a recusa pela nota morta no SAP olha o documento, não o aviso.
/// </summary>
public class ShipmentLoadsDismissFiscalAlertService(IUnitOfWork db, ShipmentLoadsChangeLogService changeLog)
{
    public async Task ExecuteAsync(Guid loadKey, string userName)
    {
        var load = await db.Context.ShipmentLoads.FirstOrDefaultAsync(x => x.Key == loadKey)
                   ?? throw new NotFoundException("Carga não encontrada.");

        if (load.FiscalAlert is null && load.FiscalAlertAt is null)
            return;

        changeLog.Register(load.Key, ShipmentLoadChangeLogFields.FiscalAlert, load.FiscalAlert, null, userName);

        load.FiscalAlert = null;
        load.FiscalAlertAt = null;
        load.UpdatedAt = DateTime.Now;
        load.UpdatedBy = userName;

        await db.SaveChangesAsync();
    }
}
