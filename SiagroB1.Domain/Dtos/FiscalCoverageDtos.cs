using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos;

/// <summary>
/// Real, Fiscal e Saldo da cobertura fiscal (GAC-1226 §6) de uma carga, contrato ou documento de saída. Calculado na
/// leitura, nunca gravado. Kg com 3 casas e R$ com 2. Com a cobertura desligada ou em STANDALONE, só
/// <see cref="Enabled"/> = false.
/// </summary>
public class FiscalCoverageSummaryDto
{
    public bool Enabled { get; set; }
    public DateTime? StartDate { get; set; }

    /// <summary>Há entrega com documento anterior ao início da cobertura: fica fora de tudo.</summary>
    public bool HasOlderDeliveries { get; set; }

    /// <summary>A menos avançada entre as entregas apuradas; None quando nenhuma foi apurada.</summary>
    public CoverageAssessment Assessment { get; set; }

    /// <summary>Faturado: vínculos vigentes (ativos e pendentes) de NF viva.</summary>
    public decimal InvoicedQuantity { get; set; }
    public decimal InvoicedAmount { get; set; }
    public int AuthorizedCount { get; set; }
    public int PendingCount { get; set; }

    /// <summary>Expedido da carga (<c>ShipmentLoad.TotalQuantity</c>); 0 no contrato.</summary>
    public decimal ShippedQuantity { get; set; }

    /// <summary>Descarregado segundo os tickets; nulo sem ticket.</summary>
    public decimal? DischargedQuantity { get; set; }

    /// <summary>Conferido (líquido das entregas encerradas); nulo sem conferência.</summary>
    public decimal? CheckedQuantity { get; set; }

    public decimal? RealQuantity { get; set; }

    /// <summary>Nulo quando alguma entrega apurada é de contrato sem preço em R$ (<see cref="MissingPrice"/>).</summary>
    public decimal? RealAmount { get; set; }

    public decimal FiscalQuantity { get; set; }
    public decimal FiscalAmount { get; set; }
    public decimal? BalanceQuantity { get; set; }
    public decimal? BalanceAmount { get; set; }

    /// <summary>"Sem preço em R$": contrato sem preço confirmado ou em moeda estrangeira.</summary>
    public bool MissingPrice { get; set; }

    /// <summary>
    /// Produto sem conversão da unidade para kg: o Real, o descarregado e o conferido ficam desconhecidos (nulos) e o Saldo
    /// não é dado como dentro da tolerância. Mesmo texto da recusa na confirmação.
    /// </summary>
    public string? UnitWarning { get; set; }

    /// <summary>O Saldo está dentro da tolerância da configuração (sem apuração, também).</summary>
    public bool WithinTolerance { get; set; }

    /// <summary>NF acima do expedido, gravado na carga.</summary>
    public decimal InvoiceExcessQuantity { get; set; }

    /// <summary>Entregas sem apuração: fora do Real e do Fiscal do Saldo. Contagem de documentos; kg e R$ do Fiscal delas.</summary>
    public int UnassessedCount { get; set; }
    public decimal UnassessedQuantity { get; set; }
    public decimal UnassessedAmount { get; set; }

    public List<FiscalCoverageLinkDto> Links { get; set; } = [];
    public List<FiscalCoverageDeliveryDto> Deliveries { get; set; } = [];

    /// <summary>Só no escopo do documento: saldo de cada linha para o "Vincular saldo" (§5.4). Vazio nos outros.</summary>
    public List<FiscalCoverageLineBalanceDto> LineBalances { get; set; } = [];

    /// <summary>
    /// O escopo é um documento só fiscal (complemento ou devolução fiscal, GAC-1226): ele não entrega nada, só cobre
    /// entregas. Falso nos escopos de carga e contrato.
    /// </summary>
    public bool IsAdjustment { get; set; }

    /// <summary>"Complement" ou "FiscalReturn" quando <see cref="IsAdjustment"/>; nulo nos demais.</summary>
    public string? AdjustmentKind { get; set; }

    /// <summary>
    /// Parte do <see cref="FiscalQuantity"/> e do <see cref="FiscalAmount"/> que vem de documentos de ajuste vigentes
    /// (complemento +, devolução fiscal −). O <see cref="InvoicedQuantity"/> e o <see cref="InvoicedAmount"/> não os somam.
    /// </summary>
    public decimal AdjustmentQuantity { get; set; }
    public decimal AdjustmentAmount { get; set; }

    /// <summary>
    /// Ajustes contábeis (GAC-1226 parte B, §5.3) <c>Active</c> das entregas apuradas, com sinal. Fora do Fiscal e do
    /// faturado: <see cref="BalanceQuantity"/> = Real − Fiscal − ajuste contábil.
    /// </summary>
    public decimal AccountingAdjustmentQuantity { get; set; }
    public decimal AccountingAdjustmentAmount { get; set; }

    /// <summary>Só no escopo do documento: é devolução do cliente (devolução fiscal com NF emitida pelo cliente).</summary>
    public bool IssuedByCustomer { get; set; }
}

/// <summary>
/// Linha do documento de saída e quanto dela já está vinculado (vínculos não estornados), em kg e R$ — o mesmo saldo que
/// o "Vincular saldo" confere. Kg pelo fator da conciliação de compras; R$ pelo <c>Total</c> da linha. Devolução, negativa.
/// </summary>
public class FiscalCoverageLineBalanceDto
{
    public Guid SalesInvoiceItemKey { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal LineQuantity { get; set; }
    public decimal LineAmount { get; set; }
    public decimal LinkedQuantity { get; set; }
    public decimal LinkedAmount { get; set; }

    /// <summary>
    /// Só em documento de ajuste: kg e R$ ainda a ratear, em módulo e nunca negativos (teto da linha menos os vínculos
    /// pendentes e ativos, a mesma conta do rateio). Documento cancelado ou com a confirmação estornada: 0.
    /// </summary>
    public decimal RemainingQuantity { get; set; }
    public decimal RemainingAmount { get; set; }

    /// <summary>Linha só de valor: kg da linha, vinculado e a ratear são sempre 0.</summary>
    public bool ValueOnly { get; set; }
}

/// <summary>Vínculo de cobertura como a tela mostra. Situações em texto (nome do enum).</summary>
public class FiscalCoverageLinkDto
{
    public Guid Key { get; set; }
    public Guid SalesInvoiceKey { get; set; }
    public Guid SalesInvoiceItemKey { get; set; }
    public Guid DeliveryItemKey { get; set; }
    public Guid SalesContractKey { get; set; }
    public Guid? ShipmentLoadKey { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public string TaxDocumentNumber { get; set; } = string.Empty;
    public string AccessKey { get; set; } = string.Empty;
    public string ContractCode { get; set; } = string.Empty;
    public string LoadCode { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;

    /// <summary>
    /// O vínculo é de ajuste: documento de ajuste (Kind Complement ou FiscalReturn) ou ajuste contábil (Kind
    /// AccountingAdjustment, sem documento: chaves do documento <see cref="Guid.Empty"/>, número e chave vazios).
    /// </summary>
    public bool IsAdjustment { get; set; }
    public string Origin { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string NfeStatus { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }

    /// <summary>Só no ajuste contábil: motivo e referência do lançamento contábil no SAP.</summary>
    public string? AdjustmentReason { get; set; }
    public string? AccountingReference { get; set; }
}

/// <summary>Entrega (linha do documento de saída) num contrato: Real, Fiscal e Saldo dela.</summary>
public class FiscalCoverageDeliveryDto
{
    public Guid DeliveryItemKey { get; set; }
    public Guid SalesInvoiceKey { get; set; }
    public Guid SalesContractKey { get; set; }
    public Guid? ShipmentLoadKey { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public string TaxDocumentNumber { get; set; } = string.Empty;
    public string LoadCode { get; set; } = string.Empty;
    public string ContractCode { get; set; } = string.Empty;
    public CoverageAssessment Assessment { get; set; }
    public decimal FiscalQuantity { get; set; }
    public decimal FiscalAmount { get; set; }

    /// <summary>Parte do Fiscal que vem de documentos de ajuste vigentes (complemento +, devolução fiscal −).</summary>
    public decimal AdjustmentQuantity { get; set; }
    public decimal AdjustmentAmount { get; set; }

    /// <summary>Ajustes contábeis <c>Active</c> do par entrega × contrato, com sinal: Saldo = Real − Fiscal − ajuste contábil.</summary>
    public decimal AccountingAdjustmentQuantity { get; set; }
    public decimal AccountingAdjustmentAmount { get; set; }

    /// <summary>Nulo sem apuração.</summary>
    public decimal? RealQuantity { get; set; }

    /// <summary>Nulo sem apuração ou sem preço em R$.</summary>
    public decimal? RealAmount { get; set; }

    public decimal? BalanceQuantity { get; set; }
    public decimal? BalanceAmount { get; set; }

    /// <summary>
    /// Só no "Vincular saldo" (<c>FiscalCoverageLinkableDeliveries</c>): ainda há, nesta entrega e contrato, vínculo do
    /// sistema da linha da NF estornado à mão a recompor (<see cref="RestorableQuantity"/> &gt; 0). Aí o teto da tela é o
    /// maior entre a falta de NF da entrega e o que há a recompor, dentro do saldo da linha (conferência real de 21/12/2026).
    /// Somente leitura.
    /// </summary>
    public bool RestoresReversedLink { get; set; }

    /// <summary>kg (positivo) dos vínculos do sistema estornados à mão menos os manuais vigentes criados depois; nunca negativo.</summary>
    public decimal RestorableQuantity { get; set; }

    /// <summary>R$ (positivo) na mesma conta de <see cref="RestorableQuantity"/>.</summary>
    public decimal RestorableAmount { get; set; }
}

/// <summary>
/// Chaves da cobertura que as telas de carga, contrato e documento precisam (a configuração SAP é só do ADMIN).
/// Tudo falso/nulo em STANDALONE ou com a cobertura desligada.
/// </summary>
public class FiscalCoverageOptionsDto
{
    public bool Enabled { get; set; }
    public bool AdvanceBillingEnabled { get; set; }
    public DateTime? StartDate { get; set; }

    /// <summary>Pode estornar e vincular à mão: FISCAL_COVERAGE_MANAGE ou papel ADMIN.</summary>
    public bool CanManage { get; set; }

    /// <summary>Ajustes fiscais de venda ligados (chave da configuração SAP).</summary>
    public bool AdjustmentsEnabled { get; set; }

    /// <summary>Pode ratear depois e estornar ajustes: FISCAL_ADJUSTMENT_MANAGE ou papel ADMIN.</summary>
    public bool CanManageAdjustments { get; set; }

    /// <summary>Cobertura fiscal da compra ligada (SAPB1, cobertura de venda ligada, chave de compra e data de início).</summary>
    public bool PurchaseEnabled { get; set; }

    /// <summary>
    /// Utilizações padrão da entrega futura na compra, para o formulário do Documento de Entrada pré-preencher as linhas.
    /// Nulas quando não configuradas ou com <see cref="PurchaseEnabled"/> falso.
    /// </summary>
    public int? FutureDeliveryMotherUsageCode { get; set; }
    public int? FutureDeliveryRemittanceUsageCode { get; set; }
}

/// <summary>
/// Aviso antes de confirmar o cancelamento da NF (GAC-1226 §8, RG10). Avisa, não bloqueia: quem recusa por prazo é a
/// SEFAZ. Vazio (sem texto, sem dependentes) em STANDALONE ou com a cobertura desligada. Horas na base do relógio local do
/// servidor, a mesma de <c>SalesInvoice.NfeAuthorizedAt</c>.
/// </summary>
public class NfeCancellationWarningDto
{
    /// <summary>Autorização da NF-e; nula sem NF-e autorizada.</summary>
    public DateTime? AuthorizedAt { get; set; }

    /// <summary>Horas completas desde a autorização; nula sem autorização.</summary>
    public int? HoursSinceAuthorization { get; set; }

    /// <summary>Prazo regular de cancelamento: o da filial; sem ele, o da configuração SAP.</summary>
    public int DeadlineHours { get; set; }

    public bool PastDeadline { get; set; }
    public bool LoadShipped { get; set; }
    public bool LoadDischarged { get; set; }

    /// <summary>Texto configurado do aviso (padrão quando não configurado).</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Documentos que impedem o cancelamento, já descritos ("devolução 000123 (Confirmada)").</summary>
    public List<string> Dependents { get; set; } = [];

    /// <summary>
    /// Vínculos de complemento e devolução fiscal vigentes sobre as entregas desta NF: o cancelamento os estorna (o saldo
    /// volta a ratear). Só informativo, não impede o cancelamento.
    /// </summary>
    public List<NfeCancellationAdjustmentLinkDto> ReversedAdjustmentLinks { get; set; } = [];
}

/// <summary>Vínculo de ajuste fiscal que o cancelamento da NF estorna (GAC-1226 parte A, RG10).</summary>
public class NfeCancellationAdjustmentLinkDto
{
    /// <summary>"complemento 000123" ou "devolução fiscal 000124", pelo número do documento do ajuste.</summary>
    public string Document { get; set; } = string.Empty;

    /// <summary>Kg do vínculo, com sinal.</summary>
    public decimal Quantity { get; set; }

    /// <summary>R$ do vínculo, com sinal.</summary>
    public decimal Amount { get; set; }
}
