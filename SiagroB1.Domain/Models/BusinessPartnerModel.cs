using System.ComponentModel.DataAnnotations;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Models;

public class BusinessPartnerModel
{
    /// <summary>Em STANDALONE pode chegar vazio quando a série escolhida é automática: o serviço gera o código.</summary>
    [Key]
    public string CardCode { get; set; } = string.Empty;

    /// <summary>Série de numeração escolhida (Automático/Manual). Gravada na criação e imutável depois.</summary>
    public Guid? DocNumberKey { get; set; }

    public required string CardName { get; set; }
    
    public string? CardFName { get; set; }
    
    public string? CardType { get; set; }
    
    public string? TaxId { get; set; }
    
    public string? QryGroup23 { get;  set; }
    
    public string? Notes { get; set; }

    /// <summary>
    /// Cadastro inativo no SAP (GAC-1196): não pode ser ESCOLHIDO em registro novo nem numa troca,
    /// mas continua resolvendo nos documentos que já o usam. Sempre false em STANDALONE.
    /// </summary>
    public bool Inactive { get; set; }

    public string? StateRegistration { get; set; }

    public StateRegistrationIndicator? StateRegistrationIndicator { get; set; }

    public List<string> NfeEmails { get; set; } = new();

    public string? Phone { get; set; }

    public int? PaymentConditionCode { get; set; }

    public bool IsRuralProducer { get; set; }

    public RuralProducerType? RuralProducerType { get; set; }

    public string? RuralProducerCpf { get; set; }

    public bool RuralPayrollOption { get; set; }

    /// <summary>Código do parceiro no sistema de origem. Opcional. Só STANDALONE.</summary>
    public string? IntegrationKey { get; set; }

    /// <summary>Conta contábil e item contábil padrão. Só STANDALONE.</summary>
    public string? DefaultLedgerAccountCode { get; set; }

    public string? DefaultAccountingItemCode { get; set; }
    
    public ICollection<AddressModel> Addresses { get; set; } = new List<AddressModel>();
}