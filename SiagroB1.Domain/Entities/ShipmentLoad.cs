using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Shared.Base;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Carga: o documento-pivô do fluxo de saída — <c>1:N romaneios → 1 ShipmentLoad ← 1:N
/// documentos de saída</c>. A nota não conhece romaneio: chega nele pela carga.
/// </summary>
/// <remarks>
/// <b>A carga nasce do PLANEJAMENTO, não dos romaneios.</b> A Logística a cria informando placa,
/// motorista, transportadora, produto, armazém e frete — em <see cref="ShipmentLoadStatus.Planned"/>,
/// com <see cref="TotalQuantity"/> zero — e os romaneios de embarque (<c>SalesShipment</c>) são
/// VINCULADOS depois, o que a leva a <see cref="ShipmentLoadStatus.Open"/>. Esvaziá-la a devolve
/// a <c>Planned</c>. O caminho inverso (montar a carga a partir de uma seleção de romaneios) foi
/// removido: existe um único jeito de criar uma carga.
/// <para>
/// Os romaneios vinculados são homogêneos em <see cref="TruckCode"/>, <see cref="ItemCode"/> e
/// <c>BranchCode</c> — essa é a trava. <see cref="WarehouseCode"/> é
/// informativo e NÃO trava nada; <see cref="CardCode"/> também não trava os romaneios.
/// </para>
/// <para>
/// <see cref="TotalQuantity"/> soma <c>GrossWeight</c> dos romaneios, e não <c>NetWeight</c>,
/// por continuidade estrita com o faturamento — é o bruto que vira a quantidade da nota.
/// Trocar mudaria silenciosamente o volume faturado de toda a operação.
/// </para>
/// </remarks>
[Table("SHIPMENT_LOADS")]
[Index(nameof(Code), IsUnique = true)]
public class ShipmentLoad : DocumentEntity
{
    [Column(TypeName = "VARCHAR(50) NOT NULL")]
    public string? Code { get; set; }

    public DateTime LoadDate { get; set; } = DateTime.Now.Date;

    /// <summary>
    /// Natureza da carga (GAC-1175): expedição ou remoção. Escolhido na criação e imutável —
    /// <c>ShipmentLoadsUpdateService</c> não o recebe.
    /// </summary>
    public ShipmentLoadType LoadType { get; set; } = ShipmentLoadType.Normal;

    public ShipmentLoadStatus Status { get; set; } = ShipmentLoadStatus.Planned;

    [Column(TypeName = "VARCHAR(10) NOT NULL")]
    public required string ItemCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? ItemName { get; set; }

    [Column(TypeName = "VARCHAR(4) NOT NULL")]
    public required string UnitOfMeasureCode { get; set; }

    [Column(TypeName = "VARCHAR(10) NOT NULL")]
    public string? TruckCode { get; set; }

    [Column(TypeName = "VARCHAR(11) NULL")]
    public string? TruckDriverCode { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string? TruckDriverName { get; set; }

    /// <summary>Placas das carretas/reboques (GAC-1226 parte B), texto livre; vai ao SAP só no texto das observações da nota (a placa do cavalo segue no campo próprio).</summary>
    [Column(TypeName = "VARCHAR(60)")]
    public string? TrailerPlates { get; set; }

    [Column(TypeName = "VARCHAR(10) NOT NULL")]
    public string? WarehouseCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? WarehouseName { get; set; }

    /// <summary>
    /// Transportadora do carregamento. Parceiro de negócio, gravado desnormalizado e SEM FK:
    /// em modo SAPB1 as tabelas locais de parceiro ficam vazias e uma FK obrigatória viraria
    /// INNER JOIN, zerando a coleção inteira.
    /// </summary>
    [Column(TypeName = "VARCHAR(10)")]
    public string? CarrierCardCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? CarrierName { get; set; }

    /// <summary>
    /// Cliente informado pela Logística no planejamento da carga.
    /// </summary>
    /// <remarks>
    /// Desde 24/11/2026 (GAC-1226) filtra as NFs do SAP e as liberações oferecidas no vínculo. Continua
    /// SEM efeito em saldo, romaneio e documento: NÃO participa de nenhum cálculo, NÃO é validado contra
    /// os romaneios vinculados e NÃO alimenta o documento de saída. O cliente real da nota vem
    /// da liberação de entrega escolhida no faturamento — quem fixa o destino é o contrato, não
    /// a carga. Alterar este campo não muda nada no sistema, por decisão do cliente: a Logística
    /// registra o que sabe no momento do planejamento, e a informação correta chega depois,
    /// pelas expedições e pelos documentos de saída. NÃO ligar regra de negócio além do filtro do vínculo.
    /// </remarks>
    [Column(TypeName = "VARCHAR(10)")]
    public string? CardCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? CardName { get; set; }

    /// <summary>Carregamento com excesso de peso ("Excesso S/N" do formulário da Logística).</summary>
    public bool HasExcess { get; set; }

    /// <summary>
    /// Valor do frete negociado para o carregamento. Anulável de propósito, para distinguir
    /// "não informado" de "frete zero". Mesma escala de <c>StorageTransaction.FreightPrice</c>.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,2)")]
    public decimal? FreightPrice { get; set; }

    /// <summary>
    /// Persistido-derivado: soma do <c>GrossWeight</c> dos romaneios VINCULADOS à carga.
    /// Escritor único: <c>ShipmentLoadsRecalculateTotalService</c>, chamado pela vinculação e
    /// pela desvinculação. Nasce ZERO na criação pela Logística, que ainda não tem romaneio —
    /// e é esse zero que mantém a carga em <c>Planned</c>.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal TotalQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado: soma das notas VIVAS da carga (pendente e confirmada contam;
    /// cancelada não; devolução CONFIRMADA abate a origem). Escritor único:
    /// <c>ShipmentLoadsRecalculateInvoicedService</c>.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal InvoicedQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado: soma do <c>GrossWeight</c> das devoluções em armazém geradas pela
    /// RECUSA desta carga (romaneios <c>SalesShipmentReturn</c> com
    /// <c>RefusedFromShipmentLoadKey</c> apontando para ela, exceto cancelados). Escritor
    /// único: <c>ShipmentLoadsRecalculateReturnedService</c>, chamado de dentro de
    /// <c>ShipmentLoadsRecalculateInvoicedService</c>.
    /// </summary>
    /// <remarks>
    /// É o terceiro termo do saldo, e existe porque a mercadoria devolvida a um armazém saiu
    /// FISICAMENTE da carga: a devolução confirmada zera o <see cref="InvoicedQuantity"/>, e sem
    /// este termo a carga voltaria a oferecer para faturamento um volume que já está creditado
    /// em outro armazém.
    /// </remarks>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal ReturnedToWarehouseQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado: soma do peso dos tickets de descarga da carga (GAC-1171). Escritor
    /// único: <c>ShipmentLoadDischargesRecalculateService</c>. Existe para o cabeçalho confrontar
    /// descarregado × embarcado; NÃO entra em saldo nem faturamento; a Descarregada lê o ticket por
    /// LINHA (<c>SalesInvoiceItem.TicketDeliveredQuantity</c>), não esta soma.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal DischargedQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado: Σ <c>OutgoingQuantity</c> dos transbordos da carga (GAC-1181) — o
    /// quarto termo do saldo. Escritor único: <c>ShipmentLoadsRecalculateInvoicedService</c>,
    /// pelo mesmo motivo do terceiro termo (o status depende dele).
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal TransshippedQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado: Σ do peso dos romaneios de Quebra de trajeto da carga (GAC-1213) — o
    /// quinto termo do saldo. Escritor único: <c>ShipmentLoadsRecalculateInvoicedService</c>, pelo
    /// mesmo motivo dos outros termos (o status depende dele).
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal TransitLossQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado (GAC-1226): Σ da diferença (QE − QNF, com sinal) dos registros de divergência ABERTOS
    /// da carga — o sexto termo do saldo. Positivo quando a NF do SAP cobre menos que o efetivo.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal InvoiceDivergenceQuantity { get; set; }

    /// <summary>
    /// Persistido-derivado (GAC-1226 cobertura fiscal): kg faturado acima do expedido, com NF antecipada viva e volume
    /// expedido. Escritor único: <c>ShipmentLoadsRecalculateInvoicedService</c>. Do servidor: a criação zera e a edição
    /// da carga não o recebe.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal InvoiceExcessQuantity { get; set; }

    /// <summary>Alerta fiscal da carga, exibido na tela.</summary>
    [Column(TypeName = "NVARCHAR(500)")]
    public string? FiscalAlert { get; set; }

    public DateTime? FiscalAlertAt { get; set; }

    /// <summary>Registros de divergência entre o efetivo da carga e as NFs do SAP vinculadas.</summary>
    public virtual ICollection<SalesInvoiceDivergence> InvoiceDivergences { get; } = [];

    /// <summary>
    /// Persistido-derivado (GAC-1176): a carga está <see cref="ShipmentLoadStatus.InTransshipment"/>
    /// e a parada em aberto é uma TRANSFERÊNCIA entre armazéns de terceiros — as telas leem "Em
    /// transferência" em vez de "Em transbordo". Escritor único:
    /// <c>ShipmentLoadsRecalculateInvoicedService</c>.
    /// </summary>
    /// <remarks>
    /// Coluna, e não <c>[NotMapped]</c>: propriedade não mapeada some do EDM e as listas não a
    /// conseguiriam selecionar.
    /// </remarks>
    public bool IsInTransfer { get; set; }

    [Column(TypeName = "VARCHAR(500)")]
    public string? Comments { get; set; }

    /// <summary>
    /// Motivo informado no cancelamento da carga (obrigatório na ação de cancelar).
    /// </summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? CancellationReason { get; set; }

    /// <summary>
    /// Token de concorrência otimista (SQL Server rowversion). É a ÚNICA proteção real contra
    /// duas notas parciais simultâneas: ambas passam pelos guards e só aqui a segunda falha.
    /// </summary>
    [Timestamp]
    public byte[]? RowVersion { get; set; }

    public virtual ICollection<StorageTransaction> Transactions { get; } = [];

    public virtual ICollection<SalesInvoice> Invoices { get; } = [];

    public virtual ICollection<ShipmentLoadMovement> Movements { get; } = [];

    /// <summary>
    /// Anotações da carga. Chama-se <c>CommentEntries</c>, e não <c>Comments</c>, porque
    /// <see cref="Comments"/> já é a "Observações" escalar do cabeçalho.
    /// </summary>
    public virtual ICollection<ShipmentLoadComment> CommentEntries { get; } = [];

    /// <summary>
    /// Log campo a campo do que o usuário digitou. Complementa <see cref="Movements"/>, que
    /// narra o que aconteceu com o saldo.
    /// </summary>
    public virtual ICollection<ShipmentLoadChangeLog> ChangeLogs { get; } = [];

    /// <summary>Tickets de descarga da carga (GAC-1171).</summary>
    public virtual ICollection<ShipmentLoadDischarge> Discharges { get; } = [];

    /// <summary>Transbordos da carga (GAC-1181).</summary>
    public virtual ICollection<ShipmentLoadTransshipment> Transshipments { get; } = [];

    /// <summary>Contratos de compra planejados para a carga (GAC-1185); informativos.</summary>
    public virtual ICollection<ShipmentLoadPlannedPurchaseContract> PlannedPurchaseContracts { get; } = [];

    /// <summary>Contratos de venda planejados para a carga (GAC-1185); informativos.</summary>
    public virtual ICollection<ShipmentLoadPlannedSalesContract> PlannedSalesContracts { get; } = [];

    /// <summary>Documentos anexados à carga (GAC-1171).</summary>
    public virtual ICollection<ShipmentLoadAttachment> Attachments { get; } = [];

    /// <summary>
    /// Devoluções em armazém geradas pela RECUSA desta carga. Coleção separada de
    /// <see cref="Transactions"/> de propósito: aquela é o que foi EMBARCADO na carga, esta é o
    /// que voltou dela. Ver <c>StorageTransaction.RefusedFromShipmentLoadKey</c>.
    /// </summary>
    public virtual ICollection<StorageTransaction> RefusalReturns { get; } = [];

    /// <summary>
    /// Saldo a faturar, derivado dos seis persistidos. Carga cancelada não tem saldo.
    /// </summary>
    /// <remarks>
    /// GAC-1226 §7.3: com NF antecipada o faturado pode passar do expedido (sobra em <see cref="InvoiceExcessQuantity"/>,
    /// ou nada expedido ainda, em <see cref="ShipmentLoadStatus.AdvanceInvoiced"/>). O saldo nunca aparece negativo.
    /// </remarks>
    [NotMapped]
    public decimal AvailableQuantity => Status is ShipmentLoadStatus.Cancelled or ShipmentLoadStatus.AdvanceInvoiced
                                        || InvoiceExcessQuantity > decimal.Zero
        ? decimal.Zero
        : CalculateAvailableQuantity(
            TotalQuantity, InvoicedQuantity, ReturnedToWarehouseQuantity, TransshippedQuantity,
            TransitLossQuantity, InvoiceDivergenceQuantity);

    /// <summary>
    /// Regra de arredondamento do saldo, compartilhada com quem precisa avaliá-lo antes de
    /// gravar (ex.: <c>ShipmentLoadsBillingGuardService</c>).
    /// </summary>
    /// <remarks>
    /// Os abatimentos são de naturezas diferentes e se somam sem se sobrepor:
    /// <paramref name="invoicedQuantity"/> é o volume COMERCIALMENTE consumido pelas notas
    /// vivas, <paramref name="returnedToWarehouseQuantity"/> é o volume que saiu
    /// FISICAMENTE da carga de volta para um armazém, e <paramref name="transshippedQuantity"/>
    /// é o volume que saiu para um transbordo (GAC-1181) e <paramref name="transitLossQuantity"/>
    /// é o volume perdido no trajeto (GAC-1213) e <paramref name="invoiceDivergenceQuantity"/> é a diferença
    /// com sinal entre o efetivo e a NF do SAP vinculada (GAC-1226). Uma recusa que devolve mercadoria ao
    /// armazém primeiro devolve o saldo comercial (a devolução confirmada abate a origem) e só
    /// então o retira pelo segundo termo — nunca o mesmo volume duas vezes.
    /// </remarks>
    public static decimal CalculateAvailableQuantity(
        decimal totalQuantity,
        decimal invoicedQuantity,
        decimal returnedToWarehouseQuantity,
        decimal transshippedQuantity,
        decimal transitLossQuantity,
        decimal invoiceDivergenceQuantity) =>
        decimal.Round(
            totalQuantity - invoicedQuantity - returnedToWarehouseQuantity - transshippedQuantity - transitLossQuantity
                - invoiceDivergenceQuantity,
            3, MidpointRounding.ToEven);

    [NotMapped]
    public bool IsFullyInvoiced => AvailableQuantity <= decimal.Zero;
}
