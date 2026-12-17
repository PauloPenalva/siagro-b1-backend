using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.ShipmentLoads;

/// <summary>
/// Edição dos dados cadastrais da carga informados pela Logística.
/// </summary>
/// <remarks>
/// Duas travas se sobrepõem:
/// <list type="bullet">
/// <item><b>Planejamento (GAC-1180)</b> — placa, data e produto só mudam enquanto a carga é
/// <c>Planned</c>. São as decisões da Logística que os romaneios vinculados passam a refletir;
/// fora de Planejada travam, inclusive na <c>Returned</c>, que já passou pelo faturamento.</item>
/// <item><b>Fiscal</b> — em <c>PartiallyInvoiced</c> e <c>Invoiced</c> unidade e filial também
/// travam, porque já viraram linha de nota.</item>
/// </list>
/// Motorista, transportadora, frete, excesso, cliente, armazém e observações seguem editáveis em
/// qualquer status vivo — o caso real de "o motorista trocou depois de carregar". A trava da
/// transportadora depois do carregamento vive só na tela (GAC-1170). <c>Cancelled</c> é documento
/// morto: nada editável.
/// <para>
/// <b>A placa ainda é conferida contra os romaneios.</b> Ela é a chave de homogeneidade da
/// vinculação, então trocá-la com romaneio de outra placa vinculado deixaria a carga
/// inconsistente com a própria composição. A recusa nomeia o romaneio conflitante, e o caminho é
/// desvincular antes.
/// </para>
/// </remarks>
public class ShipmentLoadsUpdateService(
    IUnitOfWork db,
    ShipmentLoadsMovementLogService movementLog,
    ShipmentLoadsChangeLogService changeLog)
{
    /// <param name="trailerPlatesProvided">
    /// Falso quando o cliente nem mandou <c>TrailerPlates</c>: o valor gravado fica. Mandado, mesmo vazio, vale
    /// (vazio limpa) — a tela sempre envia.
    /// </param>
    public async Task<ShipmentLoad> ExecuteAsync(
        ShipmentLoad input, string userName, bool trailerPlatesProvided = true)
    {
        var load = await db.Context.ShipmentLoads
                       .FirstOrDefaultAsync(x => x.Key == input.Key) ??
                   throw new NotFoundException($"Shipment load not found key {input.Key}");

        if (load.Status == ShipmentLoadStatus.Cancelled)
            throw new ApplicationException(
                $"A carga {load.Code} está cancelada e não pode ser alterada.");

        Validate(input);
        if (trailerPlatesProvided)
            input.TrailerPlates = ShipmentLoadsCreateService.NormalizeTrailerPlates(input.TrailerPlates);
        else
            input.TrailerPlates = load.TrailerPlates;

        var planningFieldsLocked = load.Status != ShipmentLoadStatus.Planned;

        if (planningFieldsLocked)
            EnsurePlanningFieldsUnchanged(load, input);

        // Descarregada e Concluída são estados POSTERIORES a Faturada (GAC-1171): os campos
        // fiscais seguem travados. A Faturada antecipada (GAC-1226) também: a NF já foi emitida.
        var fiscalFieldsLocked = load.Status is ShipmentLoadStatus.PartiallyInvoiced
            or ShipmentLoadStatus.Invoiced or ShipmentLoadStatus.Discharged
            or ShipmentLoadStatus.Completed or ShipmentLoadStatus.RefusalPending
            or ShipmentLoadStatus.TransitLoss or ShipmentLoadStatus.AdvanceInvoiced;

        if (fiscalFieldsLocked)
            EnsureFiscalFieldsUnchanged(load, input);

        await EnsureTruckChangeIsSafeAsync(load, input);

        var changes = DescribeChanges(load, input);

        // Travados, os três já foram conferidos como iguais — mas a data só no DIA: a tela manda
        // "yyyy-MM-dd" e sobrescrever mudaria a hora gravada sem ninguém ter pedido.
        if (!planningFieldsLocked)
        {
            load.LoadDate = input.LoadDate;
            load.TruckCode = input.TruckCode;
            load.ItemCode = input.ItemCode;
            load.ItemName = input.ItemName;
        }

        load.TruckDriverCode = input.TruckDriverCode;
        load.TruckDriverName = input.TruckDriverName;
        load.CarrierCardCode = input.CarrierCardCode;
        load.CarrierName = input.CarrierName;
        load.CardCode = input.CardCode;
        load.CardName = input.CardName;
        load.WarehouseCode = input.WarehouseCode;
        load.WarehouseName = input.WarehouseName;
        load.HasExcess = input.HasExcess;
        load.FreightPrice = input.FreightPrice;
        load.Comments = input.Comments;
        load.TrailerPlates = input.TrailerPlates;

        if (!fiscalFieldsLocked)
        {
            load.BranchCode = input.BranchCode;
            load.UnitOfMeasureCode = input.UnitOfMeasureCode;
        }

        load.UpdatedAt = DateTime.Now;
        load.UpdatedBy = userName;

        try
        {
            await db.BeginTransactionAsync();

            if (changes.Count > 0)
            {
                movementLog.Register(
                    load.Key,
                    ShipmentLoadMovementType.Updated,
                    decimal.Zero,
                    load.AvailableQuantity,
                    DescribeNarrative(changes),
                    userName);

                foreach (var change in changes)
                    changeLog.Register(load.Key, change.Field, change.Old, change.New, userName);
            }

            await db.SaveChangesAsync();

            await db.CommitAsync();
        }
        catch
        {
            await db.RollbackAsync();
            throw;
        }

        return load;
    }

    private static void Validate(ShipmentLoad input)
    {
        if (string.IsNullOrWhiteSpace(input.BranchCode))
            throw new ApplicationException("Informe a filial da carga.");

        if (string.IsNullOrWhiteSpace(input.TruckCode))
            throw new ApplicationException("Informe a placa do veículo.");

        if (string.IsNullOrWhiteSpace(input.ItemCode))
            throw new ApplicationException("Informe o produto da carga.");

        if (string.IsNullOrWhiteSpace(input.UnitOfMeasureCode))
            throw new ApplicationException("Informe a unidade de medida do produto.");

        if (string.IsNullOrWhiteSpace(input.WarehouseCode))
            throw new ApplicationException("Informe o armazém de carga.");

        if (input.FreightPrice is < 0)
            throw new ApplicationException("O valor do frete não pode ser negativo.");
    }

    /// <summary>
    /// GAC-1180: fora de Planejada, placa, data e produto não mudam. Roda ANTES da trava fiscal
    /// para que a mensagem nomeie o status real da carga.
    /// </summary>
    private static void EnsurePlanningFieldsUnchanged(ShipmentLoad load, ShipmentLoad input)
    {
        var status = ShipmentLoadChangeLogFields.DescribeStatus(load.Status);

        if (input.TruckCode != load.TruckCode)
            throw new ApplicationException(
                $"A carga {load.Code} está {status} e a placa não pode mais ser alterada.");

        if (input.LoadDate.Date != load.LoadDate.Date)
            throw new ApplicationException(
                $"A carga {load.Code} está {status} e a data não pode mais ser alterada.");

        if (input.ItemCode != load.ItemCode)
            throw new ApplicationException(
                $"A carga {load.Code} está {status} e o produto não pode mais ser alterado.");
    }

    private static void EnsureFiscalFieldsUnchanged(ShipmentLoad load, ShipmentLoad input)
    {
        if (input.ItemCode != load.ItemCode)
            throw new ApplicationException(
                $"A carga {load.Code} já foi faturada e o produto não pode mais ser alterado.");

        if (input.UnitOfMeasureCode != load.UnitOfMeasureCode)
            throw new ApplicationException(
                $"A carga {load.Code} já foi faturada e a unidade de medida não pode mais ser alterada.");

        if (input.BranchCode != load.BranchCode)
            throw new ApplicationException(
                $"A carga {load.Code} já foi faturada e a filial não pode mais ser alterada.");
    }

    /// <summary>
    /// Trocar a placa só é seguro enquanto nenhum romaneio de outra placa estiver vinculado.
    /// </summary>
    private async Task EnsureTruckChangeIsSafeAsync(ShipmentLoad load, ShipmentLoad input)
    {
        if (input.TruckCode == load.TruckCode)
            return;

        var conflicting = await db.Context.StorageTransactions
            .Where(x => x.ShipmentLoadKey == load.Key && x.TruckCode != input.TruckCode)
            .Select(x => new { x.Code, x.TruckCode })
            .FirstOrDefaultAsync();

        if (conflicting == null)
            return;

        throw new ApplicationException(
            $"O romaneio {conflicting.Code} vinculado à carga {load.Code} é do veículo " +
            $"{conflicting.TruckCode}. Desvincule-o antes de trocar a placa da carga.");
    }

    /// <summary>
    /// Uma alteração de campo, na forma que serve às DUAS saídas: a linha do log (código, de,
    /// para) e a frase da narrativa da Movimentação (rótulo, de, para).
    /// </summary>
    private readonly record struct FieldChange(
        string Field, string Label, string? Old, string? New);

    /// <summary>
    /// Descreve o que mudou ANTES de a entidade rastreada ser sobrescrita — depois da atribuição
    /// não haveria mais com o que comparar.
    /// </summary>
    /// <remarks>
    /// Uma única lista alimenta o log campo a campo e a descrição concatenada da Movimentação.
    /// Duas fontes divergiriam com o tempo.
    /// </remarks>
    private static List<FieldChange> DescribeChanges(ShipmentLoad load, ShipmentLoad input)
    {
        var changes = new List<FieldChange>();

        void Compare(string field, string label, string? before, string? after)
        {
            if ((before ?? string.Empty) != (after ?? string.Empty))
                changes.Add(new FieldChange(field, label, before, after));
        }

        Compare(ShipmentLoadChangeLogFields.TruckCode, "Veículo", load.TruckCode, input.TruckCode);
        Compare(ShipmentLoadChangeLogFields.TruckDriver, "Motorista",
            load.TruckDriverName, input.TruckDriverName);
        Compare(ShipmentLoadChangeLogFields.Carrier, "Transportadora",
            load.CarrierName, input.CarrierName);
        Compare(ShipmentLoadChangeLogFields.CardCode, "Cliente", load.CardName, input.CardName);
        Compare(ShipmentLoadChangeLogFields.Warehouse, "Armazém",
            load.WarehouseCode, input.WarehouseCode);
        Compare(ShipmentLoadChangeLogFields.Item, "Produto", load.ItemCode, input.ItemCode);
        Compare(ShipmentLoadChangeLogFields.UnitOfMeasure, "Unidade",
            load.UnitOfMeasureCode, input.UnitOfMeasureCode);
        Compare(ShipmentLoadChangeLogFields.Branch, "Filial", load.BranchCode, input.BranchCode);
        Compare(ShipmentLoadChangeLogFields.Comments, "Observações", load.Comments, input.Comments);

        if (load.LoadDate.Date != input.LoadDate.Date)
            changes.Add(new FieldChange(
                ShipmentLoadChangeLogFields.LoadDate, "Data",
                ShipmentLoadChangeLogFields.DescribeDate(load.LoadDate),
                ShipmentLoadChangeLogFields.DescribeDate(input.LoadDate)));

        if (load.HasExcess != input.HasExcess)
            changes.Add(new FieldChange(
                ShipmentLoadChangeLogFields.HasExcess, "Excesso",
                ShipmentLoadChangeLogFields.DescribeBoolean(load.HasExcess),
                ShipmentLoadChangeLogFields.DescribeBoolean(input.HasExcess)));

        if (load.FreightPrice != input.FreightPrice)
            changes.Add(new FieldChange(
                ShipmentLoadChangeLogFields.FreightPrice, "Valor do frete",
                ShipmentLoadChangeLogFields.DescribeFreightPrice(load.FreightPrice),
                ShipmentLoadChangeLogFields.DescribeFreightPrice(input.FreightPrice)));

        return changes;
    }

    /// <summary>
    /// A frase da narrativa, no formato que a Movimentação sempre teve. Preservada byte a byte:
    /// há teste de regressão sobre este texto.
    /// </summary>
    private static string DescribeNarrative(IEnumerable<FieldChange> changes) =>
        "Dados da carga alterados: "
        + string.Join("; ", changes.Select(c => $"{c.Label}: '{c.Old}' para '{c.New}'"))
        + ".";
}
