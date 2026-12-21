using System.Globalization;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Códigos gravados na coluna <c>Field</c> de <see cref="ShipmentLoadChangeLog"/>. São contrato
/// com a tela: o formatter do frontend traduz cada código para o rótulo em pt-BR. Não renomeie
/// sem migrar as linhas já gravadas.
/// </summary>
public static class ShipmentLoadChangeLogFields
{
    /// <summary>
    /// Comentário da carga (coleção <c>CommentEntries</c>). Mesma string usada pelos contratos e
    /// pelos documentos — é o que permite reusar <c>ContractCommentRules</c> sem tocar em nada.
    /// Singular de propósito: <see cref="Comments"/> é a OBSERVAÇÃO do cabeçalho.
    /// </summary>
    public const string Comment = "Comment";

    public const string LoadDate = "LoadDate";
    public const string TruckCode = "TruckCode";
    public const string TruckDriver = "TruckDriver";
    public const string Carrier = "Carrier";
    public const string CardCode = "CardCode";
    public const string Warehouse = "Warehouse";
    public const string Item = "Item";
    public const string UnitOfMeasure = "UnitOfMeasure";
    public const string Branch = "Branch";
    public const string HasExcess = "HasExcess";
    public const string FreightPrice = "FreightPrice";

    /// <summary>Observação escalar do cabeçalho. Plural, distinto de <see cref="Comment"/>.</summary>
    public const string Comments = "Comments";

    public const string Status = "Status";
    public const string CancellationReason = "CancellationReason";

    /// <summary>
    /// Ticket de descarga da carga (coleção <c>Discharges</c>, GAC-1171). Inclusão, alteração e
    /// exclusão passam por aqui: é dado DIGITADO, e o log da carga é o lugar dele. A Movimentação
    /// não recebe nada, porque o saldo da carga não muda.
    /// </summary>
    public const string Discharge = "Discharge";

    /// <summary>
    /// Contrato de compra PLANEJADO da carga (GAC-1185). Inclusão grava só <c>NewValue</c> e
    /// remoção só <c>OldValue</c>, com o código do contrato (e a quantidade, se houver).
    /// </summary>
    public const string PlannedPurchaseContract = "PlannedPurchaseContract";

    /// <summary>Contrato de venda PLANEJADO da carga (GAC-1185); mesmo formato de <see cref="PlannedPurchaseContract"/>.</summary>
    public const string PlannedSalesContract = "PlannedSalesContract";

    /// <summary>Aviso fiscal da carga dispensado pelo usuário (GAC-1226 §8): <c>OldValue</c> é o texto do aviso.</summary>
    public const string FiscalAlert = "FiscalAlert";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>
    /// Data como ela aparece no log. Formatar no servidor mantém "de" e "para" comparáveis
    /// mesmo que a máscara da tela mude depois — e a tela não teria como saber que aquela linha
    /// é uma data: <c>OldValue</c>/<c>NewValue</c> são texto livre.
    /// </summary>
    public static string DescribeDate(DateTime value) => value.ToString("dd/MM/yyyy", PtBr);

    public static string DescribeBoolean(bool value) => value ? "Sim" : "Não";

    /// <summary>
    /// Nulo devolve nulo: o log já usa nulo para "não havia valor", e "frete não informado" é
    /// diferente de "frete zero".
    /// </summary>
    public static string? DescribeFreightPrice(decimal? value) =>
        value?.ToString("N2", PtBr);

    public static string DescribeStatus(ShipmentLoadStatus status) => status switch
    {
        ShipmentLoadStatus.Planned => "Planejada",
        ShipmentLoadStatus.Open => "Carregada",
        ShipmentLoadStatus.PartiallyInvoiced => "Faturada Parcial",
        ShipmentLoadStatus.Invoiced => "Faturada",
        ShipmentLoadStatus.Cancelled => "Cancelada",
        ShipmentLoadStatus.Returned => "Devolvida",
        ShipmentLoadStatus.Completed => "Concluída",
        ShipmentLoadStatus.InTransshipment => "Em Transbordo",
        ShipmentLoadStatus.Discharged => "Descarregada",
        ShipmentLoadStatus.RefusalPending => "Recusa aguardando NF-e",
        ShipmentLoadStatus.TransitLoss => "Quebra de trajeto",
        ShipmentLoadStatus.AdvanceInvoiced => "Faturada antecipada",
        _ => status.ToString(),
    };

    /// <summary>
    /// Ticket como ele aparece no log: número e peso juntos, porque o log é texto livre e uma
    /// linha só com o peso não diria de qual ticket ele é.
    /// </summary>
    public static string DescribeDischarge(string ticketNumber, decimal quantity) =>
        $"{ticketNumber} — {quantity.ToString("N3", PtBr)}";

    /// <summary>
    /// O ticket com o rateio (GAC-1171, rateio): "123 — 35.000,000 (000100: 20.000,000; 000101:
    /// 15.000,000)". Nota ainda sem número aparece como "(sem número)". O serviço de log trunca em
    /// 500 caracteres.
    /// </summary>
    public static string DescribeDischarge(
        string ticketNumber, decimal quantity, IEnumerable<(string? InvoiceNumber, decimal Quantity)> shares)
    {
        var parts = shares
            .Select(share =>
                $"{(string.IsNullOrWhiteSpace(share.InvoiceNumber) ? "(sem número)" : share.InvoiceNumber)}: " +
                share.Quantity.ToString("N3", PtBr))
            .ToList();

        var head = DescribeDischarge(ticketNumber, quantity);

        return parts.Count == 0 ? head : $"{head} ({string.Join("; ", parts)})";
    }

    /// <summary>
    /// "CC000001", "CC000001 (item 2)" ou "CC000001 (item 2) — 500,000": o código do contrato, o
    /// item da liberação planejada (ausente nas linhas anteriores à rodada 2 do GAC-1185) e, se
    /// informada, a quantidade planejada.
    /// </summary>
    public static string DescribePlannedContract(string? contractCode, int? releaseRowId, decimal? plannedQuantity)
    {
        var head = releaseRowId is null
            ? contractCode ?? string.Empty
            : $"{contractCode} (item {releaseRowId})";

        return plannedQuantity is null
            ? head
            : $"{head} — {plannedQuantity.Value.ToString("N3", PtBr)}";
    }
}
