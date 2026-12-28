using System.ComponentModel.DataAnnotations.Schema;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Shared.Base;

namespace SiagroB1.Domain.Entities;

/// <summary>
/// Documento fiscal de ENTRADA: NF do fornecedor, compra de mercadoria para comercialização,
/// faturamento antecipado de venda futura do produtor rural e suas remessas, insumo, serviço, e a
/// devolução emitida pelo cliente (<see cref="PurchaseInvoiceType.Return"/>).
///
/// Espelha <see cref="SalesInvoice"/> de propósito: as duas são lidas lado a lado, e manter a mesma
/// forma é o que evita a divergência que a antiga <c>CustomerReturn</c> criou ao virar entidade
/// separada.
///
/// Nesta fase é documento de CONTROLE E CONCILIAÇÃO: não move saldo de contrato, não grava linha de
/// ledger e não toca em romaneio. O efeito de negócio chega na Fase 3, pelo <c>UsageEffect</c> da
/// natureza de operação de cada linha.
/// </summary>
[Table("PURCHASE_INVOICES")]
public class PurchaseInvoice : DocumentEntity, INfeDocument, IAccountingAssignment
{
    public PurchaseInvoiceType InvoiceType { get; set; } = PurchaseInvoiceType.Normal;

    public DocumentIssuerType IssuerType { get; set; } = DocumentIssuerType.ThirdParty;

    public InvoiceStatus InvoiceStatus { get; set; } = InvoiceStatus.Pending;

    /// <summary>
    /// Número INTERNO do documento (DE000001), gerado pelo numerador <c>DocNumbers</c>
    /// (<c>TransactionCode.PurchaseInvoice</c>) na criação, para todo tipo de entrada. Nunca muda depois.
    /// </summary>
    [Column(TypeName = "VARCHAR(9)")]
    public string? InvoiceNumber { get; set; }

    /// <summary>Emitente: fornecedor, produtor ou cliente devolvendo. Sem FK — cadastro dual-mode.</summary>
    [Column(TypeName = "VARCHAR(15) NOT NULL")]
    public required string CardCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? CardName { get; set; }

    /// <summary>Número da nota fiscal, como emitida.</summary>
    [Column(TypeName = "VARCHAR(9)")]
    public string? TaxDocumentNumber { get; set; }

    /// <summary>Série da nota fiscal.</summary>
    [Column(TypeName = "VARCHAR(3)")]
    public string? TaxDocumentSeries { get; set; }

    /// <summary>
    /// Chave da NF-e. Única entre as não canceladas.
    ///
    /// O nome fica em português para casar com <see cref="SalesInvoice.ChaveNFe"/> — exceção
    /// consciente à regra de identificadores em inglês, porque as duas entidades são irmãs diretas
    /// e são lidas juntas o tempo todo.
    /// </summary>
    [Column(TypeName = "VARCHAR(44)")]
    public string? ChaveNFe { get; set; }

    /// <summary>Tipo do documento fiscal (spec terceiro-chave D2). Emissão própria é sempre <see cref="TaxDocumentKind.Nfe"/>.</summary>
    public TaxDocumentKind TaxDocumentKind { get; set; } = TaxDocumentKind.Nfe;

    /// <summary>
    /// Protocolo de autorização da NF-e do fornecedor, devolvido pela consulta à SEFAZ no confirmar (filial em
    /// Produção). Só o servidor grava.
    /// </summary>
    [Column(TypeName = "VARCHAR(20)")]
    public string? SupplierNfeProtocol { get; set; }

    /// <summary>Quando a consulta à SEFAZ autorizou a NF-e do fornecedor. Só o servidor grava.</summary>
    public DateTime? SupplierNfeCheckedAt { get; set; }

    /// <summary>Emissão, como declarada pelo emitente.</summary>
    public DateTime? IssueDate { get; set; } = DateTime.Now.Date;

    /// <summary>Entrada/lançamento na empresa. Pode ser posterior à emissão.</summary>
    public DateTime? PostingDate { get; set; } = DateTime.Now.Date;

    /// <summary>
    /// Total DECLARADO pelo emitente (<c>ICMSTot/vNF</c> do XML).
    ///
    /// Coexiste com <see cref="TotalInvoiceItems"/>, que é a soma das linhas, e divergirem é
    /// INFORMAÇÃO de conciliação — não erro. Frete e impostos entram no declarado e não nas linhas.
    /// É por isso que este campo não pode virar derivado.
    /// </summary>
    [Column(TypeName = "DECIMAL(18,2) DEFAULT 0")]
    public decimal TotalDocumentValue { get; set; }

    /// <summary>
    /// Informações complementares do contribuinte (<c>infAdic/infCpl</c> do XML), guardadas cruas.
    ///
    /// É AQUI que o emitente escreve, em texto livre, as referências que o layout não estrutura por
    /// linha. Exibido na tela: é a cola do operador para fazer a amarração.
    /// </summary>
    [Column(TypeName = "VARCHAR(MAX)")]
    public string? TaxPayerComments { get; set; }

    /// <summary>Observação do cabeçalho. Não confundir com <see cref="CommentEntries"/>.</summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? Comments { get; set; }

    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal GrossWeight { get; set; }

    [Column(TypeName = "DECIMAL(18,3) DEFAULT 0")]
    public decimal NetWeight { get; set; }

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

    [Column(TypeName = "VARCHAR(10)")]
    public string? TruckCode { get; set; }

    [Column(TypeName = "VARCHAR(15)")]
    public string? TruckingCompanyCode { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? TruckingCompanyName { get; set; }

    public FreightTerms FreightTerms { get; set; }

    /// <summary>Condição de pagamento (NF-e STANDALONE): vira cobr/dup e pag na entrada própria. Sem FK, como na saída.</summary>
    public int? PaymentConditionCode { get; set; }

    /// <summary>
    /// Devolução de compra criada pelo "Devolver" a partir de uma entrada própria autorizada: sai com NF-e
    /// PRÓPRIA de saída (finalidade 4). Só <c>PurchaseInvoicesNfeReturnCreateService</c> grava <c>true</c>.
    /// </summary>
    public bool IsNfeReturn { get; set; }

    // --- Retenções de serviço (spec 2026-10-17 §2): fotografia das alíquotas da natureza, editável enquanto Pendente ---
    /// <summary>Base das retenções: Σ total geral das linhas (ou o que o usuário informou, com <see cref="WithholdingsManual"/>).</summary>
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithholdingBase { get; set; }
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithheldIss { get; set; }
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithheldIrrf { get; set; }
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithheldInss { get; set; }
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithheldPis { get; set; }
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithheldCofins { get; set; }
    [Column(TypeName = "DECIMAL(18,2)")] public decimal WithheldCsll { get; set; }

    /// <summary>Verdadeiro quando o usuário editou os valores: o recálculo preserva e só valida.</summary>
    public bool WithholdingsManual { get; set; }

    // --- NF-e (mesmas colunas do documento de saída, spec 2a §9.1) ---
    public NfeStatus NfeStatus { get; set; } = NfeStatus.None;

    public NfeEnvironment? NfeEnvironment { get; set; }

    [Column(TypeName = "VARCHAR(8)")]
    public string? NfeRandomCode { get; set; }

    [Column(TypeName = "VARCHAR(20)")]
    public string? NfeProtocol { get; set; }

    public DateTime? NfeAuthorizedAt { get; set; }

    [Column(TypeName = "VARCHAR(4)")]
    public string? NfeStatusCode { get; set; }

    [Column(TypeName = "VARCHAR(500)")]
    public string? NfeStatusReason { get; set; }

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

    // --- Nota de entrada lançada no SAP B1 (GAC-1226 fatia 3). Só o servidor grava: create e PATCH nunca
    // (PurchaseInvoiceSapLock). Estornar, Cancelar e a sincronização decidem por SapDocEntry != null. ---

    /// <summary>DocEntry do esboço (ODRF) que o Confirmar criou e que virou a nota. Nulo = sem esboço.</summary>
    public int? SapDraftEntry { get; set; }

    /// <summary>DocEntry da nota de entrada do SAP (OPCH) lançada por este documento. Nulo = não lançada pelo Siagro.</summary>
    public int? SapDocEntry { get; set; }

    /// <summary>DocNum da nota de entrada do SAP (exibição). Gravado junto com <see cref="SapDocEntry"/>.</summary>
    public int? SapDocNum { get; set; }

    /// <summary>A nota do <see cref="SapDocEntry"/> foi lançada no SAP pelo fiscal e adotada: o Siagro não a cancela nem altera.</summary>
    public bool SapAdopted { get; set; }

    /// <summary>Aviso da sincronização ou do lançamento no SAP, exibido no documento. Nulo = sem aviso.</summary>
    [Column(TypeName = "VARCHAR(500)")]
    public string? SapPendingReason { get; set; }

    /// <summary>Quando o aviso de <see cref="SapPendingReason"/> foi detectado pela primeira vez, em hora local do servidor.</summary>
    public DateTime? SapPendingAt { get; set; }

    /// <summary>
    /// Códigos de retenção do SAP (OWHT.WTCode) da contra-nota do produtor, separados por vírgula ("E008,E009,E010"),
    /// "NONE" (sem retenção) ou nulo (ainda não escolhido). Escolha do usuário; ver <c>PurchaseInvoiceSapWithholding</c>.
    /// </summary>
    [Column(TypeName = "VARCHAR(100)")]
    public string? SapWithholdingCodes { get; set; }

    /// <summary>Soma das retenções (PCH5) lidas do SAP depois do lançamento. Só o servidor grava.</summary>
    [Column(TypeName = "DECIMAL(18,2)")]
    public decimal? SapWithheldAmount { get; set; }

    /// <summary>O status desta entidade não é anulável; a interface comum o lê como na saída.</summary>
    InvoiceStatus? INfeDocument.InvoiceStatus => InvoiceStatus;

    /// <summary>
    /// Documento de origem. É como a NF de REMESSA aponta a NF de venda futura que a antecipou —
    /// mesmo mecanismo de <see cref="SalesInvoice.SalesInvoiceOriginKey"/>.
    /// </summary>
    public Guid? PurchaseInvoiceOriginKey { get; set; }
    public virtual PurchaseInvoice? PurchaseInvoiceOrigin { get; set; }

    /// <summary>
    /// Contra-nota: a escrituração da NF-e do produtor de que esta entrada própria nasceu (spec 2026-10-10 §4). Só o
    /// "Gerar contra-nota" grava. Preenchido = documento só para a SEFAZ: estoque fiscal, título, tributação e relatórios
    /// olham a escrituração (D13). Colunas próprias, e não <see cref="PurchaseInvoiceOriginKey"/>, que é remessa/devolução
    /// e alimenta o saldo devolvível (D12).
    /// </summary>
    public Guid? ProducerInvoiceKey { get; set; }
    public virtual PurchaseInvoice? ProducerInvoice { get; set; }

    /// <summary>
    /// Romaneio de lote de armazenagem de terceiro que esta nota de custódia cumpre (spec 2026-10-12 §3.3). Própria
    /// (gerada pela ação no romaneio) ou escrituração da NF-e do depositante, escolhida pelo usuário.
    /// </summary>
    public Guid? CustodyStorageTransactionKey { get; set; }

    /// <summary>
    /// Papel da nota de custódia, gravado SÓ pela StorageCustodyGuard a partir da natureza das linhas, a cada gravação, confirmação e emissão; o corpo da API não o define.
    /// </summary>
    public StorageCustodyRole CustodyRole { get; set; }

    /// <summary>Papel na entrega futura da compra (GAC-1226 parte B): NF mãe, remessa ou documento comum.</summary>
    public PurchaseFutureDeliveryRole FutureDeliveryRole { get; set; }

    /// <summary>Quando o saldo a entregar da NF mãe foi encerrado. Só o servidor grava, como os dois abaixo.</summary>
    public DateTime? FutureDeliveryClosedAt { get; set; }

    [Column(TypeName = "VARCHAR(100)")]
    public string? FutureDeliveryClosedBy { get; set; }

    [Column(TypeName = "VARCHAR(500)")]
    public string? FutureDeliveryClosedReason { get; set; }

    [Column(TypeName = "VARCHAR(200)")]
    public string? XmlFileName { get; set; }

    /// <summary>XML original: prova documental, e permite reprocessar se a leitura mudar.</summary>
    [Column(TypeName = "VARBINARY(MAX)")]
    public byte[]? XmlData { get; set; }

    public ICollection<PurchaseInvoiceItem> Items { get; set; } = [];

    /// <summary>UF de início da prestação do frete (CT-e, <c>UFIni</c>).</summary>
    [Column(TypeName = "VARCHAR(2)")]
    public string? FreightStartState { get; set; }

    /// <summary>UF de término da prestação do frete (CT-e, <c>UFFim</c>).</summary>
    [Column(TypeName = "VARCHAR(2)")]
    public string? FreightEndState { get; set; }

    /// <summary>Município de início da prestação (CT-e, <c>xMunIni</c>).</summary>
    [Column(TypeName = "VARCHAR(60)")]
    public string? FreightStartCity { get; set; }

    /// <summary>Município de término da prestação (CT-e, <c>xMunFim</c>).</summary>
    [Column(TypeName = "VARCHAR(60)")]
    public string? FreightEndCity { get; set; }

    /// <summary>CNPJ/CPF do tomador do frete, só dígitos.</summary>
    [Column(TypeName = "VARCHAR(14)")]
    public string? FreightPayerTaxId { get; set; }

    /// <summary>CST do ICMS lido do XML do CT-e; informativo.</summary>
    [Column(TypeName = "VARCHAR(3)")]
    public string? CteIcmsCst { get; set; }

    /// <summary>Valor do ICMS lido do XML do CT-e; informativo.</summary>
    [Column(TypeName = "DECIMAL(19,2)")]
    public decimal? CteIcmsValue { get; set; }

    /// <summary>Documentos transportados pelo CT-e (<c>infDoc</c>), por chave de acesso.</summary>
    public ICollection<PurchaseInvoiceTransportedDocument> TransportedDocuments { get; set; } = [];

    /// <summary>
    /// Comentários do documento: anotações com data, hora e autor, editáveis a qualquer tempo.
    /// Chama-se <c>CommentEntries</c>, e não <c>Comments</c>, porque <see cref="Comments"/> já é o
    /// escalar de "Observações" do cabeçalho.
    /// </summary>
    public ICollection<PurchaseInvoiceComment> CommentEntries { get; set; } = [];

    /// <summary>Log de alterações do documento. Hoje só recebe as linhas de comentário.</summary>
    public ICollection<PurchaseInvoiceChangeLog> ChangeLogs { get; set; } = [];

    /// <summary>CC-e registradas da NF-e (somente leitura; rota declarada no PurchaseInvoicesNfeCorrectionsController).</summary>
    public ICollection<PurchaseInvoiceNfeCorrection> NfeCorrections { get; set; } = [];

    [NotMapped]
    public decimal TotalInvoiceItems => Items.Sum(i => i.Total);

    [NotMapped]
    public decimal TotalInvoiceTaxes => Items.Sum(i => i.TotalTaxes);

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

    /// <summary>Funrural retido das linhas (spec 2026-10-09 §3.3). Não entra no vNF.</summary>
    [NotMapped]
    public decimal TotalFunrural => Items.Sum(i => i.FunruralValue);

    /// <summary>
    /// Líquido a pagar ao produtor (na devolução, a receber): total geral − Funrural retido. É o que a Fase 2 do
    /// financeiro vai usar quando o título nascer da nota.
    /// </summary>
    [NotMapped]
    public decimal NetPayable => GrandTotal - TotalFunrural - TotalWithheld;

    /// <summary>Retenções de serviço do cabeçalho (ISS, IRRF, INSS, PIS, COFINS, CSLL — spec 2026-10-17 §2).</summary>
    [NotMapped]
    public decimal TotalWithheld => WithheldIss + WithheldIrrf + WithheldInss + WithheldPis + WithheldCofins + WithheldCsll;

    public void AddItem(PurchaseInvoiceItem item)
    {
        item.PurchaseInvoice = this;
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
