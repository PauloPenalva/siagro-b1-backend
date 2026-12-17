using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Entities
{
    [Table("BRANCHS")]
    public class Branch
    {
        [Key]
        [Column(TypeName = "VARCHAR(14) NOT NULL", Order = 1)]
        public string? Code { get; set; }

        [Column(TypeName = "VARCHAR(100) NOT NULL")]
        public required string BranchName { get; set; }
        
        [Column(TypeName = "VARCHAR(50) NOT NULL")]
        public string? ShortName { get; set; }
        
        [Column(TypeName = "VARCHAR(14) NOT NULL")]
        public string? TaxId { get; set; }

        /// <summary>
        /// UF da filial, sem FK para STATES — coerente com o restante do cadastro.
        /// É o lado esquerdo da comparação que decide entre CFOP dentro e fora do estado.
        ///
        /// Nulável porque as filiais existentes não têm o dado e não há backfill possível
        /// (a UF não é derivável de nada que já esteja gravado). A resolução do CFOP trata
        /// a ausência como erro de negócio explícito, nunca como silêncio.
        /// </summary>
        [Column(TypeName = "VARCHAR(2)")]
        public string? StateCode { get; set; }

        /// <summary>
        /// Regime tributário (CRT) da NF-e. Decide CST (CRT 2/3) ou CSOSN (CRT 1/4) na linha.
        /// Nulável: as filiais existentes não têm o dado, e só a emissão de NF-e o exige.
        /// </summary>
        public TaxRegime? TaxRegime { get; set; }

        /// <summary>
        /// "Emite NF-e pelo Siagro". Junto com Erp=STANDALONE é o que liga o cálculo de tributos
        /// e a trava da linha do documento de saída — ver <c>TaxCalculationGate</c>. Em SAPB1 é
        /// oculta e ignorada.
        /// </summary>
        public bool IssuesNfe { get; set; }

        /// <summary>
        /// Filial só histórica (ex.: empresas desativadas trazidas do legado). Não pode ser ESCOLHIDA em
        /// registro novo nem em troca de filial (<c>InactiveBranchGuardInterceptor</c>); o que já aponta para ela
        /// continua consultável e editável, e os filtros de consulta seguem mostrando.
        /// </summary>
        public bool Inactive { get; set; }

        /// <summary>Produto padrão do CT-e importado: a importação ainda não conhece a natureza do frete.</summary>
        [Column(TypeName = "VARCHAR(50)")]
        public string? FreightServiceItemCode { get; set; }

        /// <summary>
        /// Natureza de devolução de compra de terceiro (spec terceiro D3): aplicada sozinha a todas as linhas da devolução
        /// de uma entrada de terceiro. De Saída e ativa. Sem FK, como as demais referências a natureza.
        /// </summary>
        public int? ThirdPartyPurchaseReturnUsageCode { get; set; }

        /// <summary>Regime de PIS/COFINS (spec 2026-10-17 §1): cumulativo (Lucro Presumido, padrão) ou não cumulativo (Lucro Real).</summary>
        public PisCofinsRegime PisCofinsRegime { get; set; } = PisCofinsRegime.Cumulative;

        // --- Emitente da NF-e STANDALONE (ocultos e não validados em SAPB1). ---

        /// <summary>Razão social do emitente (<c>emit/xNome</c>). O <see cref="BranchName"/> é rótulo interno.</summary>
        [Column(TypeName = "VARCHAR(60)")]
        public string? LegalName { get; set; }

        /// <summary>Nome fantasia (<c>xFant</c>).</summary>
        [Column(TypeName = "VARCHAR(60)")]
        public string? TradeName { get; set; }

        /// <summary>Inscrição estadual (<c>IE</c>).</summary>
        [Column(TypeName = "VARCHAR(14)")]
        public string? StateRegistration { get; set; }

        [Column(TypeName = "VARCHAR(60)")]
        public string? Street { get; set; }

        [Column(TypeName = "VARCHAR(60)")]
        public string? StreetNumber { get; set; }

        [Column(TypeName = "VARCHAR(60)")]
        public string? Complement { get; set; }

        /// <summary>Bairro (<c>xBairro</c>).</summary>
        [Column(TypeName = "VARCHAR(60)")]
        public string? District { get; set; }

        /// <summary>Município do IBGE: dá o <c>cMun</c>/<c>xMun</c> e, nos 2 primeiros dígitos, o <c>cUF</c>.</summary>
        [Column(TypeName = "VARCHAR(7)")]
        [ForeignKey(nameof(Municipality))]
        public string? MunicipalityCode { get; set; }

        public virtual Municipality? Municipality { get; set; }

        /// <summary>CEP, 8 dígitos sem máscara.</summary>
        [Column(TypeName = "VARCHAR(8)")]
        public string? ZipCode { get; set; }

        [Column(TypeName = "VARCHAR(14)")]
        public string? Phone { get; set; }

        /// <summary>Código da sequência de numeração de NF no SAP usada ao criar a nota de venda (GAC-1226 parte B).</summary>
        public int? SapNfSequenceCode { get; set; }

        /// <summary>Depósito do SAP usado nas linhas da nota de venda desta filial (GAC-1226 parte B).</summary>
        [Column(TypeName = "VARCHAR(8)")]
        public string? SapWarehouseCode { get; set; }

        /// <summary>Emite contra-nota de produtor (só SAPB1, GAC-1226 fatia 4). Padrão false.</summary>
        public bool IssuesProducerCounterNote { get; set; }

    /// <summary>Prazo de cancelamento da NF-e desta filial, em horas; nulo = o da configuração SAP (GAC-1226).</summary>
    public int? NfeCancellationDeadlineHours { get; set; }
    }
}