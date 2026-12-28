using SiagroB1.Domain.Enums;

namespace SiagroB1.Domain.Dtos;

/// <summary>
/// Rascunho do documento de entrada lido do XML — ainda NÃO gravado. Quem grava é o POST do
/// documento; a importação só interpreta o arquivo para o operador não redigitar.
///
/// É DTO, e não objeto anônimo: o anônimo sai do serializador padrão em camelCase, fora do EDM, e
/// o cliente (que lê PascalCase como todo o resto da API) recebe tudo indefinido sem erro nenhum.
/// </summary>
public class PurchaseInvoiceDraftDto
{
    public string? CardCode { get; set; }

    public string? CardName { get; set; }

    public string? TaxDocumentNumber { get; set; }

    public string? TaxDocumentSeries { get; set; }

    public string? ChaveNFe { get; set; }

    public DateTime? IssueDate { get; set; }

    /// <summary>Total declarado pelo emitente (<c>ICMSTot/vNF</c>), não a soma das linhas.</summary>
    public decimal TotalDocumentValue { get; set; }

    public string? TaxPayerComments { get; set; }

    public string? XmlFileName { get; set; }

    /// <summary>NF-e de complemento (finNFe 2) vira o documento do tipo Complemento de valor (D11); as demais, Normal.</summary>
    public PurchaseInvoiceType InvoiceType { get; set; } = PurchaseInvoiceType.Normal;

    /// <summary>NF-e (padrão) ou CT-e: o frontend decide por ele quais campos mostrar.</summary>
    public TaxDocumentKind TaxDocumentKind { get; set; } = TaxDocumentKind.Nfe;

    /// <summary>CT-e: filial cujo CNPJ é o do tomador do serviço.</summary>
    public string? BranchCode { get; set; }

    /// <summary>CT-e: UF de início da prestação.</summary>
    public string? FreightStartState { get; set; }

    /// <summary>CT-e: UF de término da prestação.</summary>
    public string? FreightEndState { get; set; }

    public string? FreightStartCity { get; set; }

    public string? FreightEndCity { get; set; }

    /// <summary>CT-e: CNPJ/CPF do tomador, só dígitos como veio no XML.</summary>
    public string? FreightPayerTaxId { get; set; }

    /// <summary>CT-e: CST do ICMS destacado pelo transportador.</summary>
    public string? CteIcmsCst { get; set; }

    /// <summary>CT-e: valor do ICMS destacado pelo transportador.</summary>
    public decimal CteIcmsValue { get; set; }

    /// <summary>CT-e: transportadora (emitente do CT-e); o mesmo parceiro de <see cref="CardCode"/>.</summary>
    public string? TruckingCompanyCode { get; set; }

    /// <summary>CT-e: nome da transportadora (cadastro; na falta, o emitente do XML).</summary>
    public string? TruckingCompanyName { get; set; }

    /// <summary>
    /// Papel sugerido na entrega futura pelos CFOPs do XML (GAC-1226 parte B); nenhum onde ela está desligada. Só sugestão:
    /// quem grava confirma ou troca.
    /// </summary>
    public PurchaseFutureDeliveryRole FutureDeliveryRole { get; set; } = PurchaseFutureDeliveryRole.None;

    /// <summary>Remessa: a NF mãe que o <c>NFref</c> do XML aponta, quando já há o documento dela.</summary>
    public Guid? FutureDeliveryMotherKey { get; set; }

    /// <summary>Número da NF mãe sugerida, para a tela mostrar sem nova leitura.</summary>
    public string? FutureDeliveryMotherNumber { get; set; }

    /// <summary>Avisos que não impedem a importação; a tela os mostra ao operador.</summary>
    public List<string> Warnings { get; set; } = [];

    public List<PurchaseInvoiceDraftItemDto> Items { get; set; } = [];
}

public class PurchaseInvoiceDraftItemDto
{
    /// <summary>Retorno de depósito: a linha da remessa que o NFref do XML referencia (spec 2026-10-10 §4).</summary>
    public Guid? SalesInvoiceItemKey { get; set; }

    /// <summary>Número da remessa vinculada, para a tela mostrar sem nova leitura.</summary>
    public string? RemittanceNumber { get; set; }

    public string? ItemCode { get; set; }

    public string? ItemName { get; set; }

    /// <summary>CFOP da linha como veio no XML (o de SAÍDA do fornecedor).</summary>
    public string? Cfop { get; set; }

    public string? UnitOfMeasureCode { get; set; }

    public decimal Quantity { get; set; }

    public decimal UnitPrice { get; set; }

    /// <summary>Número do item (nItem) na NF-e do fornecedor — é o que a devolução referencia.</summary>
    public int? NfeItemNumber { get; set; }

    /// <summary>Frete da linha no XML do fornecedor (<c>det/prod/vFrete</c>); 0 quando ausente.</summary>
    public decimal FreightValue { get; set; }

    /// <summary>Seguro da linha (<c>det/prod/vSeg</c>).</summary>
    public decimal InsuranceValue { get; set; }

    /// <summary>Desconto da linha (<c>det/prod/vDesc</c>).</summary>
    public decimal DiscountValue { get; set; }

    /// <summary>Outras despesas da linha (<c>det/prod/vOutro</c>).</summary>
    public decimal OtherExpensesValue { get; set; }

    /// <summary>Complemento de valor: o valor da linha (<c>det/prod/vProd</c>); quantidade e preço ficam zerados. 0 nos demais.</summary>
    public decimal ComplementAmount { get; set; }

    /// <summary>Complemento de ICMS: a base de cálculo da linha (<c>det/imposto/ICMS/vBC</c>); 0 nos demais.</summary>
    public decimal IcmsBase { get; set; }

    /// <summary>Complemento de ICMS: o valor do ICMS da linha (<c>det/imposto/ICMS/vICMS</c>); 0 nos demais.</summary>
    public decimal IcmsValue { get; set; }
}
