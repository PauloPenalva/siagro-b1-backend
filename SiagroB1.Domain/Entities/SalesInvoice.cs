using System.ComponentModel.DataAnnotations.Schema;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Shared.Base;

namespace SiagroB1.Domain.Entities;

[Table("SALES_INVOICES")]
public class SalesInvoice : DocumentEntity, INfeDocument, IAccountingAssignment
{
    [Column(TypeName = "VARCHAR(9)")] 
    public string? InvoiceNumber { get; set; } = string.Empty;

    public DateTime? InvoiceDate { get; set; } = DateTime.Now.Date;

    public InvoiceStatus? InvoiceStatus { get; set; }
    
    public SalesInvoiceType  InvoiceType { get; set; } = SalesInvoiceType.Normal;
    
    [Column(TypeName = "VARCHAR(15) NOT NULL")]
    public required string CardCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? CardName { get; set; } = string.Empty;  
    
    [Column(TypeName = "decimal(18,3) DEFAULT 0")]
    public decimal GrossWeight { get; set; }
    
    [Column(TypeName = "decimal(18,3) DEFAULT 0")]
    public decimal NetWeight  { get; set; }

    /// <summary>Volume da NF-e (grupo vol): quantidade de volumes — opcional, informado no documento.</summary>
    public int? VolumeQuantity { get; set; }

    /// <summary>Espécie dos volumes (GRANEL, SACO, BAG, CAIXA...) — opcional.</summary>
    [Column(TypeName = "VARCHAR(60)")]
    public string? VolumeSpecies { get; set; }

    /// <summary>Marca dos volumes — opcional.</summary>
    [Column(TypeName = "VARCHAR(60)")]
    public string? VolumeBrand { get; set; }

    /// <summary>Numeração dos volumes — opcional.</summary>
    [Column(TypeName = "VARCHAR(60)")]
    public string? VolumeNumbering { get; set; }

    [Column(TypeName = "VARCHAR(15)")]
    public string? DeliveryCardCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? DeliveryCardName { get; set; } = string.Empty; 
    
    [Column(TypeName = "VARCHAR(15) NOT NULL")]
    public string? TruckingCompanyCode { get; set; } = string.Empty;

    [Column(TypeName = "VARCHAR(200)")]
    public string? TruckingCompanyName { get; set; } = string.Empty;
    
    [Column(TypeName = "VARCHAR(10) NOT NULL")]
    public string? TruckCode { get; set; } = string.Empty;
    
    public FreightTerms FreightTerms { get; set; }
    
    [Column(TypeName = "DECIMAL(18,8) DEFAULT 0")]
    public decimal FreightCostStandard { get; set; }

    [Column(TypeName = "VARCHAR(500)")]
    public string? Comments { get; set; }
    
    /// <summary>
    /// Numero da Nota Fiscal
    /// </summary>
    [Column(TypeName = "VARCHAR(9)")]
    public string? TaxDocumentNumber  { get; set; }
    
    /// <summary>
    /// Serie da Nota Fiscal
    /// </summary>
    [Column(TypeName = "VARCHAR(3)")]
    public string? TaxDocumentSeries { get; set; }

    /// <summary>
    /// Chave da NF-e
    /// </summary>
    [Column(TypeName = "VARCHAR(44)")]
    public string? ChaveNFe { get; set; }

    /// <summary>
    /// Operação sem nota fiscal (GAC-1174): o usuário conferiu o documento e confirmou que ele
    /// não terá NF. Exclui número, série e chave — marcar apaga os três — e tira o documento do
    /// filtro "Sem Nota Fiscal", que deve listar só o que ainda falta informar.
    /// </summary>
    public bool WithoutTaxDocument { get; set; }

    /// <summary>
    /// Informações do Contribuinte (5000 = limite do infCpl da NF-e; comporta o texto do complemento fiscal do contrato)
    /// </summary>
    [Column(TypeName = "VARCHAR(5000) DEFAULT ''")]
    public string? TaxPayerComments { get; set; }
    
    /// <summary>
    /// Informações do Interesse do Fisco
    /// </summary>
    [Column(TypeName = "VARCHAR(500) DEFAULT ''")]
    public string? TaxComments { get; set; }

    /// <summary>
    /// Condição de pagamento (NF-e STANDALONE): cobr/dup e pag do XML. Sem FK. Na criação, vazia,
    /// recebe o padrão do cliente; obrigatória só na emissão.
    /// </summary>
    public int? PaymentConditionCode { get; set; }

    // --- Emissão da NF-e STANDALONE. Só a emissão escreve aqui (create e PATCH ignoram). ---

    public NfeStatus NfeStatus { get; set; } = NfeStatus.None;

    public NfeEnvironment? NfeEnvironment { get; set; }

    /// <summary><c>cNF</c>: 8 dígitos, gerado na primeira tentativa e mantido nas seguintes.</summary>
    [Column(TypeName = "VARCHAR(8)")]
    public string? NfeRandomCode { get; set; }

    [Column(TypeName = "VARCHAR(20)")]
    public string? NfeProtocol { get; set; }

    public DateTime? NfeAuthorizedAt { get; set; }

    /// <summary>Último <c>cStat</c> da SEFAZ.</summary>
    [Column(TypeName = "VARCHAR(4)")]
    public string? NfeStatusCode { get; set; }

    /// <summary>Último <c>xMotivo</c> da SEFAZ ou mensagem local.</summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? NfeStatusReason { get; set; }

    /// <summary>NF-e autorizada, mas a confirmação do documento falhou — "Concluir confirmação" refaz.</summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? NfeConfirmationError { get; set; }

    /// <summary>Protocolo do evento de cancelamento (evento 110111).</summary>
    [Column(TypeName = "VARCHAR(20)")]
    public string? NfeCancellationProtocol { get; set; }

    /// <summary><c>dhRegEvento</c> do cancelamento, hora de Brasília.</summary>
    public DateTime? NfeCancelledAt { get; set; }

    /// <summary>Justificativa (<c>xJust</c>) do cancelamento, 15 a 255 caracteres.</summary>
    [Column(TypeName = "VARCHAR(255)")]
    public string? NfeCancellationReason { get; set; }

    /// <summary>NF-e cancelada na SEFAZ, mas o cancelamento do documento falhou — "Concluir cancelamento" refaz.</summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? NfeCancellationError { get; set; }

    /// <summary>
    /// Devolução criada pelo "Devolver" de uma venda autorizada: sai com NF-e PRÓPRIA de entrada
    /// (finalidade 4). Só <c>SalesInvoicesNfeReturnCreateService</c> grava <c>true</c>; create e PATCH
    /// da API nunca.
    /// </summary>
    public bool IsNfeReturn { get; set; }

    /// <summary>
    /// Nota da devolução emitida pelo CLIENTE e apenas informada aqui (GAC-1226). Verdadeiro = há nota informada
    /// (chave, série e número já gravados nos campos da NF-e) e a NF-e própria não se transmite.
    /// </summary>
    public bool TaxDocumentIssuedByThirdParty { get; set; }

    /// <summary>Data de emissão da nota informada pelo cliente. Nula quando a nota é emitida pela empresa.</summary>
    public DateTime? TaxDocumentIssueDate { get; set; }

    /// <summary>
    /// Recusa de carga que gerou esta devolução (spec 2026-10-09). Só a recusa em dois tempos grava; a criação
    /// pela API zera e o PATCH restaura (<c>SalesInvoiceNfeLock</c>). Sem navegação de propósito: não expõe a
    /// recusa no EDM do documento.
    /// </summary>
    public Guid? ShipmentLoadRefusalKey { get; set; }

    /// <summary>
    /// Romaneio que a recusa de carga gerou para esta devolução (GAC-1213): tipo 12 (destino Armazém) ou tipo 18
    /// (Quebra de trajeto). Todas as devoluções confirmadas da mesma recusa apontam o mesmo romaneio; é por ele que o
    /// estorno acha a entrada e os irmãos. Nulo nos outros destinos e nos dados anteriores (o estorno cai na lista
    /// "Documento(s)" do Comments). Nasce na recusa e nunca muda pela API (<c>SalesInvoiceNfeLock</c>).
    /// </summary>
    public Guid? RefusalStorageTransactionKey { get; set; }

    /// <summary>
    /// DocEntry da invoice de venda (OINV) do SAP B1 vinculada a este documento (GAC-1226). Nulo = sem vínculo.
    /// Gravam a ação de vincular (vínculo manual antigo) e, no documento emitido pelo Siagro (parte B), o "Transmitir
    /// NF-e" e a adoção pela sincronização; create e PATCH da API nunca (<c>SalesInvoiceNfeLock</c>).
    /// </summary>
    public int? SapDocEntry { get; set; }

    /// <summary>
    /// DocEntry do rascunho de invoice criado no SAP pela Service Layer (GAC-1226 parte B). Nulo = sem rascunho.
    /// Só o serviço de emissão grava; create e PATCH da API nunca (<c>SalesInvoiceNfeLock</c>).
    /// </summary>
    public int? SapDraftEntry { get; set; }

    /// <summary>
    /// Tipo do vínculo com a invoice do SAP (GAC-1226): normal ou divergente em valor / quantidade e valor.
    /// Nulo = sem vínculo.
    /// </summary>
    public SapLinkType? SapLinkType { get; set; }

    /// <summary>DocNum da invoice do SAP vinculada (exibição). Gravado junto com <see cref="SapDocEntry"/>.</summary>
    public int? SapDocNum { get; set; }

    /// <summary>A invoice vinculada foi cancelada no SAP e o documento aguarda decisão do usuário.</summary>
    public bool SapCancelPending { get; set; }

    /// <summary>Motivo exibido ao usuário quando <see cref="SapCancelPending"/> é verdadeiro.</summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? SapCancelPendingReason { get; set; }

    /// <summary>
    /// Quando o cancelamento no SAP foi detectado, em horário local do servidor
    /// (o mesmo critério de <c>SapIntegrationSettings.InvoiceSyncLastRunAt</c>).
    /// </summary>
    public DateTime? SapCancelDetectedAt { get; set; }

    /// <summary>NF emitida antes da expedição (GAC-1226 cobertura fiscal).</summary>
    public bool IsAdvanceBilling { get; set; }

    /// <summary>Quando o cancelamento da nota no SAP foi confirmado.</summary>
    public DateTime? SapNoteCancelledAt { get; set; }

    /// <summary>Quando o TaxPlus confirmou a chave informada à mão como autorizada (GAC-1226 §5.3).</summary>
    public DateTime? FiscalKeyVerifiedAt { get; set; }

    /// <summary>
    /// Grava a chave de acesso informada ou alterada à mão. Chave diferente invalida a conferência no TaxPlus; a mesma
    /// chave salva de novo não mexe nela.
    /// </summary>
    public void ChangeAccessKey(string? accessKey)
    {
        if (!string.Equals(ChaveNFe, accessKey, StringComparison.Ordinal))
            FiscalKeyVerifiedAt = null;
        ChaveNFe = accessKey;
    }

    /// <summary>Documento vinculado a uma invoice de venda do SAP. Derivado; não entra no banco nem no EDM.</summary>
    [NotMapped]
    public bool IsSapLinked => SapDocEntry != null;

    /// <summary>
    /// Tipo do documento fiscal (spec 2026-10-06 D3). Só tem efeito no documento Normal da filial que emite NF-e pelo
    /// Siagro: <see cref="TaxDocumentKind.Nfe"/> sai pelo "Transmitir NF-e" depois de confirmado;
    /// <see cref="TaxDocumentKind.Other"/> (papel/talão) termina no Confirmar, com número e série digitados.
    /// Devolução é sempre <see cref="TaxDocumentKind.Nfe"/>.
    /// </summary>
    public TaxDocumentKind TaxDocumentKind { get; set; } = TaxDocumentKind.Nfe;
    
    public SalesInvoiceDeliveryStatus DeliveryStatus { get; set; } = SalesInvoiceDeliveryStatus.Open;
    
    public DateTime? DeliveryDate { get; set; }

    /// <summary>
    /// Soma de <see cref="SalesInvoiceItem.ReturnedQuantity"/> das linhas (GAC-1171, rateio). Existe
    /// no cabeçalho porque a lista de documentos mostra o selo "Dev. parcial", e uma coleção não se
    /// binda em célula de linha. Mesmo escritor único das linhas.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal ReturnedQuantity { get; set; }

    public ICollection<SalesInvoiceItem> Items { get; set; } = [];

    public ICollection<StorageTransaction> SalesTransactions { get; set; } = [];

    /// <summary>
    /// Comentários do documento: anotações com data, hora e autor, editáveis a qualquer tempo.
    /// Chama-se <c>CommentEntries</c>, e não <c>Comments</c>, porque <see cref="Comments"/> já é o
    /// escalar de "Observações" do cabeçalho.
    /// </summary>
    public ICollection<SalesInvoiceComment> CommentEntries { get; set; } = [];

    /// <summary>
    /// Log de alterações do documento. Hoje só recebe as linhas de comentário.
    /// </summary>
    public ICollection<SalesInvoiceChangeLog> ChangeLogs { get; set; } = [];

    /// <summary>CC-e registradas da NF-e (somente leitura; rota declarada no SalesInvoicesNfeCorrectionsController).</summary>
    public ICollection<SalesInvoiceNfeCorrection> NfeCorrections { get; set; } = [];
    
    /// <summary>
    /// Carga que este documento consome. No cabeçalho porque uma nota consome de UMA carga.
    /// A nulidade é o discriminador de fluxo: nula = documento legado (por romaneio solto) ou
    /// avulso; preenchida = documento de carga, que não escreve SalesTransactions.
    /// </summary>
    public Guid? ShipmentLoadKey { get; set; }
    public virtual ShipmentLoad? ShipmentLoad { get; set; }

    public Guid? SalesInvoiceOriginKey { get; set; }
    public SalesInvoice? SalesInvoiceOrigin { get; set; }

    /// <summary>
    /// Remessa para depósito: a liberação de compra cuja quantidade este documento remete ao armazém de terceiro
    /// (spec 2026-10-10 §2.2). Só o "Emitir remessa" grava. Uma liberação tem no máximo uma remessa não cancelada —
    /// regra do serviço, não do banco, porque as canceladas ficam.
    /// </summary>
    public Guid? ShipmentReleaseKey { get; set; }

    /// <summary>Fatura de armazenagem que este documento fatura (spec 2026-10-19 parte 3). Nulo nos demais.</summary>
    public Guid? StorageInvoiceKey { get; set; }
    public virtual StorageInvoice? StorageInvoice { get; set; }
    public virtual ShipmentRelease? ShipmentRelease { get; set; }

    /// <summary>
    /// Romaneio de lote de armazenagem de terceiro desta nota de custódia (devolução simbólica, retorno ou retorno
    /// simbólico — spec 2026-10-12 §3.3). Só o "Gerar nota" do romaneio grava; PUT/PATCH não o move.
    /// </summary>
    public Guid? CustodyStorageTransactionKey { get; set; }

    /// <summary>Papel da nota de custódia, gravado SÓ pela StorageCustodyGuard a partir da natureza das linhas, a cada gravação, confirmação e emissão; o corpo da API não o define.</summary>
    public StorageCustodyRole CustodyRole { get; set; }
    
    [NotMapped]
    public decimal TotalInvoiceItems => Items.Sum(i => i.Total);

    /// <summary>
    /// Total de impostos do documento, somado das linhas. Derivado, sem coluna persistida —
    /// mesmo padrão de <see cref="TotalInvoiceItems"/>.
    /// </summary>
    [NotMapped]
    public decimal TotalInvoiceTaxes => Items.Sum(i => i.TotalTaxes);

    /// <summary>IBS + CBS do documento. Informativo em 2026 — fora de <see cref="TotalInvoiceTaxes"/>.</summary>
    [NotMapped]
    public decimal TotalInvoiceIbsCbs => Items.Sum(i => i.TotalIbsCbs);

    /// <summary>Soma do frete das linhas (spec 2026-10-05 §4.2). Derivado, como <see cref="TotalInvoiceItems"/>.</summary>
    [NotMapped]
    public decimal TotalFreight => Items.Sum(i => i.FreightValue);

    /// <summary>Soma do seguro das linhas.</summary>
    [NotMapped]
    public decimal TotalInsurance => Items.Sum(i => i.InsuranceValue);

    /// <summary>Soma das outras despesas das linhas.</summary>
    [NotMapped]
    public decimal TotalOtherExpenses => Items.Sum(i => i.OtherExpensesValue);

    /// <summary>Soma do desconto das linhas.</summary>
    [NotMapped]
    public decimal TotalDiscount => Items.Sum(i => i.DiscountValue);

    /// <summary>Total geral do documento (spec D2): Σ total geral das linhas — o vNF da NF-e.</summary>
    [NotMapped]
    public decimal GrandTotal => Items.Sum(i => i.GrandTotal);
    

    /// <summary>
    /// Contrato(s) de venda das linhas do documento. Derivado, sem coluna persistida — depende
    /// de <see cref="Items"/> (e do contrato de cada linha) estar carregado: só as consultas
    /// que fazem o <c>Include</c> devolvem valor, como já acontece com
    /// <see cref="TotalInvoiceItems"/>. Nota de carga tem uma única linha e portanto um único
    /// contrato; a junção existe para os documentos avulsos, que podem ter mais de um.
    /// </summary>
    [NotMapped]
    public string? SalesContractCode => JoinDistinct(DistinctContracts().Select(c => c.Code));

    /// <summary>
    /// Complemento do(s) contrato(s) de venda das linhas. Mesmo padrão de
    /// <see cref="SalesContractCode"/>.
    /// </summary>
    [NotMapped]
    public string? SalesContractComplement => JoinDistinct(DistinctContracts().Select(c => c.Complement));

    /// <summary>
    /// Frete standard do contrato de venda do documento. Só tem significado quando o documento
    /// aponta para UM contrato — com contratos diferentes nas linhas não existe um valor único
    /// e a propriedade devolve <c>null</c> em vez de escolher um deles.
    /// </summary>
    [NotMapped]
    public decimal? SalesContractFreightCostStandard
    {
        get
        {
            var contracts = DistinctContracts();
            return contracts.Count == 1 ? contracts[0].FreightCostStandard : null;
        }
    }

    /// <summary>
    /// Peso efetivo (GAC-1195): o faturado menos o que voltou em devoluções confirmadas. É o peso
    /// que de fato seguiu para o destino na devolução parcial.
    /// </summary>
    [NotMapped]
    public decimal EffectiveQuantity => decimal.Round(NetWeight - ReturnedQuantity, 3, MidpointRounding.ToEven);

    /// <summary>
    /// Peso descarregado segundo os TICKETS de descarga da carga (GAC-1195): soma de
    /// <see cref="SalesInvoiceItem.TicketDeliveredQuantity"/>. Depende de <see cref="Items"/> carregado.
    /// ⚠️ Não se confunde com <see cref="DeliveredQuantity"/>, que é o relatório da Conferência de entregas.
    /// </summary>
    [NotMapped]
    public decimal TicketDeliveredQuantity => Items.Sum(i => i.TicketDeliveredQuantity);

    /// <summary>
    /// Quantidade entregue registrada na Conferência de entregas (GAC-1195): soma de
    /// <see cref="SalesInvoiceItem.DeliveredQuantity"/>. Depende de <see cref="Items"/> carregado.
    /// </summary>
    [NotMapped]
    public decimal DeliveredQuantity => Items.Sum(i => i.DeliveredQuantity);

    /// <summary>
    /// Documento descarregado (GAC-1195): a mesma regra da carga Descarregada
    /// (<c>ShipmentLoadsRecalculateInvoicedService.EvaluateClosureAsync</c>), aplicada a um documento só —
    /// toda linha com saldo que não voltou tem peso de ticket. A linha devolvida por inteiro não espera
    /// ticket; documento devolvido por inteiro não é descarregado.
    /// </summary>
    [NotMapped]
    public bool IsDischarged
    {
        get
        {
            var delivered = Items.Where(i => i.Quantity - i.ReturnedQuantity > 0.001m).ToList();
            return delivered.Count > 0 && delivered.All(i => i.TicketDeliveredQuantity > 0.001m);
        }
    }

    /// <summary>
    /// Conferência de entrega encerrada (GAC-1195): todas as linhas <c>Closed</c>, como "Encerrado/Aberto"
    /// nas entregas do contrato de venda. Lê as LINHAS: o <see cref="DeliveryStatus"/> do cabeçalho só
    /// muda na devolução e não acompanha a Conferência.
    /// </summary>
    [NotMapped]
    public bool IsDeliveryClosed =>
        Items.Count > 0 && Items.All(i => i.DeliveryStatus == SalesInvoiceDeliveryStatus.Closed);

    /// <summary>Contratos de venda distintos referenciados pelas linhas, na ordem das linhas.</summary>
    private List<SalesContract> DistinctContracts() =>
        Items.Select(i => i.SalesContract)
            .Where(c => c != null)
            .Select(c => c!)
            .DistinctBy(c => c.Key)
            .ToList();

    private static string? JoinDistinct(IEnumerable<string?> values)
    {
        var distinct = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return distinct.Count == 0 ? null : string.Join(" / ", distinct);
    }

    public void AddItem(SalesInvoiceItem item)
    {
        item.SalesInvoice = this;
        Items.Add(item);
    }

    /// <summary>Centro de custo (CTT). Sem FK: o cadastro é dual-mode.</summary>
    [Column(TypeName = "VARCHAR(20)")]
    public string? CostCenterCode { get; set; }

    /// <summary>Item contábil (CTD). Sem FK: validado por serviço.</summary>
    [Column(TypeName = "VARCHAR(20)")]
    public string? AccountingItemCode { get; set; }

    /// <summary>Rateio pré-configurado (CTJ). Exclusivo com centro de custo/item contábil.</summary>
    [Column(TypeName = "VARCHAR(10)")]
    public string? DistributionRuleCode { get; set; }

    /// <summary>Conta contábil. Sem FK: o cadastro é dual-mode (OACT/LEDGER_ACCOUNTS).</summary>
    [Column(TypeName = "VARCHAR(20)")]
    public string? LedgerAccountCode { get; set; }
}
