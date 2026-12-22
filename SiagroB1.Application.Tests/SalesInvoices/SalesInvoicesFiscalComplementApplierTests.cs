using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Spec 2026-10-07 §4.2: na filial que emite NF-e pelo Siagro, o faturamento aplica o complemento fiscal do contrato —
/// natureza e condição SOBRESCREVEM o corpo (D6) — e recusa o contrato sem complemento completo. Em SAPB1 vale só para o
/// documento de carga, Normal, NF-e, em filial vinculada ao SAP; fora da regra (documento solto, tipo "Outro", filial
/// desvinculada, STANDALONE sem a chave, devolução, linha sem contrato) nada muda.
/// </summary>
public class SalesInvoicesFiscalComplementApplierTests
{
    private readonly UnitOfWork _db = TestDb.CreateUnitOfWork();

    private SalesInvoicesFiscalComplementApplier Applier(string erp = "STANDALONE") =>
        new(_db, TaxTestServices.IssuanceGate(_db, erp));

    private async Task<SalesContract> SeedAsync(
        bool issuesNfe = true, string code = "CT0001", SalesContractFiscalComplement? complement = null)
    {
        if (!_db.Context.Branchs.Any())
            _db.Context.Branchs.Add(new Branch
            {
                Code = "01", BranchName = "CEAGUI", StateCode = "SP", TaxRegime = TaxRegime.Normal, IssuesNfe = issuesNfe,
            });

        var contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 1_000m);
        contract.Code = code;
        _db.Context.SalesContracts.Add(contract);

        if (complement is not null)
        {
            complement.SalesContractKey = contract.Key;
            _db.Context.SalesContractFiscalComplements.Add(complement);
        }

        await _db.SaveChangesAsync();
        return contract;
    }

    private static SalesContractFiscalComplement Complete(int usage = 3, int condition = 11, string? info = null) => new()
    {
        UsageCode = usage, PaymentConditionCode = condition, AdditionalInfo = info,
        CustomerOrderNumber = "PED-123", CustomerOrderItem = "10",
    };

    private static (SalesInvoice Invoice, SalesInvoiceItem Item) Invoice(
        Guid? contractKey, SalesInvoiceType type = SalesInvoiceType.Normal, bool nfeReturn = false)
    {
        var invoice = SalesContractsAllocationTestSupport.NewInvoice(InvoiceStatus.Pending, type);
        invoice.BranchCode = "01";
        invoice.IsNfeReturn = nfeReturn;
        invoice.PaymentConditionCode = 5;
        var item = SalesContractsAllocationTestSupport.NewItem(invoice, contractKey, releaseKey: null, 100m);
        item.UsageCode = 2;
        return (invoice, item);
    }

    [Fact]
    public async Task Gate_active_without_complement_is_refused()
    {
        var contract = await SeedAsync(code: "CT0042");
        var (invoice, _) = Invoice(contract.Key);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier().ApplyToDocumentAsync(invoice));

        Assert.Equal(
            "O contrato CT0042 não tem complemento fiscal com natureza de operação e condição de pagamento. Peça ao fiscal para completá-lo.",
            e.Message);
    }

    [Fact]
    public async Task Gate_active_with_incomplete_complement_is_refused()
    {
        var contract = await SeedAsync(complement: new SalesContractFiscalComplement { UsageCode = 3 });
        var (invoice, _) = Invoice(contract.Key);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier().ApplyToDocumentAsync(invoice));

        Assert.Contains("CT0001", e.Message);
    }

    [Fact]
    public async Task Gate_active_overwrites_usage_and_payment_condition()
    {
        var contract = await SeedAsync(complement: Complete());
        var (invoice, item) = Invoice(contract.Key);

        await Applier().ApplyToDocumentAsync(invoice);

        Assert.Equal(3, item.UsageCode);
        Assert.Equal(11, invoice.PaymentConditionCode);
    }

    [Fact]
    public async Task Order_fields_are_copied_to_the_line()
    {
        var contract = await SeedAsync(complement: Complete());
        var (invoice, item) = Invoice(contract.Key);

        await Applier().ApplyToDocumentAsync(invoice);

        Assert.Equal("PED-123", item.CustomerOrderNumber);
        Assert.Equal("10", item.CustomerOrderItem);
    }

    [Fact]
    public async Task Contract_text_goes_before_the_operator_text_and_is_not_duplicated()
    {
        var contract = await SeedAsync(complement: Complete(info: "Pedido 77"));
        var (invoice, _) = Invoice(contract.Key);
        invoice.TaxPayerComments = "Placa ABC";

        await Applier().ApplyToDocumentAsync(invoice);
        Assert.Equal("Pedido 77 | Placa ABC", invoice.TaxPayerComments);

        await Applier().ApplyToDocumentAsync(invoice);
        Assert.Equal("Pedido 77 | Placa ABC", invoice.TaxPayerComments);
    }

    [Fact]
    public async Task Contract_text_alone_when_the_operator_wrote_nothing()
    {
        var contract = await SeedAsync(complement: Complete(info: "Pedido 77"));
        var (invoice, _) = Invoice(contract.Key);

        await Applier().ApplyToDocumentAsync(invoice);

        Assert.Equal("Pedido 77", invoice.TaxPayerComments);
    }

    /// <summary>Vários contratos: os textos na ordem em que os contratos aparecem nas linhas, depois o do operador.</summary>
    [Fact]
    public async Task Contract_texts_keep_the_line_order_before_the_operator_text()
    {
        var first = await SeedAsync(complement: Complete(info: "A"));
        var second = await SeedAsync(code: "CT0002", complement: Complete(info: "B"));
        var (invoice, _) = Invoice(first.Key);
        SalesContractsAllocationTestSupport.NewItem(invoice, second.Key, releaseKey: null, 50m);
        invoice.TaxPayerComments = "operador";

        await Applier().ApplyToDocumentAsync(invoice);
        Assert.Equal("A | B | operador", invoice.TaxPayerComments);

        await Applier().ApplyToDocumentAsync(invoice);
        Assert.Equal("A | B | operador", invoice.TaxPayerComments);
    }

    /// <summary>Spec §4.2 item 3: a regra reaplicada na alteração/inclusão de linha também leva o texto, sem repetir.</summary>
    [Fact]
    public async Task Line_path_prepends_the_contract_text_once()
    {
        var contract = await SeedAsync(complement: Complete(info: "Pedido 77"));
        var (invoice, item) = Invoice(contract.Key);
        invoice.PaymentConditionCode = null;
        invoice.TaxPayerComments = "Placa ABC";

        await Applier().ApplyToLineAsync(invoice, item);
        Assert.Equal("Pedido 77 | Placa ABC", invoice.TaxPayerComments);

        await Applier().ApplyToLineAsync(invoice, item);
        Assert.Equal("Pedido 77 | Placa ABC", invoice.TaxPayerComments);
    }

    [Fact]
    public async Task Two_contracts_with_different_conditions_are_refused()
    {
        var first = await SeedAsync(complement: Complete(condition: 11));
        var second = await SeedAsync(code: "CT0002", complement: Complete(condition: 12));
        var (invoice, _) = Invoice(first.Key);
        SalesContractsAllocationTestSupport.NewItem(invoice, second.Key, releaseKey: null, 50m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier().ApplyToDocumentAsync(invoice));

        Assert.Equal("Os contratos deste documento têm condições de pagamento diferentes no complemento fiscal.", e.Message);
    }

    [Fact]
    public async Task Two_contracts_with_the_same_condition_are_applied_line_by_line()
    {
        var first = await SeedAsync(complement: Complete(usage: 3, condition: 11));
        var second = await SeedAsync(code: "CT0002", complement: Complete(usage: 4, condition: 11));
        var (invoice, firstItem) = Invoice(first.Key);
        var secondItem = SalesContractsAllocationTestSupport.NewItem(invoice, second.Key, releaseKey: null, 50m);

        await Applier().ApplyToDocumentAsync(invoice);

        Assert.Equal(3, firstItem.UsageCode);
        Assert.Equal(4, secondItem.UsageCode);
        Assert.Equal(11, invoice.PaymentConditionCode);
    }

    [Theory]
    [InlineData("SAPB1", true)]
    [InlineData("STANDALONE", false)]
    public async Task Gate_inactive_changes_nothing(string erp, bool issuesNfe)
    {
        var contract = await SeedAsync(issuesNfe: issuesNfe); // sem complemento: nem assim recusa
        var (invoice, item) = Invoice(contract.Key);

        await Applier(erp).ApplyToDocumentAsync(invoice);
        await Applier(erp).ApplyToLineAsync(invoice, item);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
        Assert.Null(item.CustomerOrderNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Return_and_own_return_change_nothing(bool nfeReturn)
    {
        var contract = await SeedAsync(); // sem complemento: a devolução não pede
        var (invoice, item) = Invoice(contract.Key, SalesInvoiceType.Return, nfeReturn);

        await Applier().ApplyToDocumentAsync(invoice);
        await Applier().ApplyToLineAsync(invoice, item);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
    }

    /// <summary>
    /// GAC-1226 parte A: o portão agora aceita o documento só fiscal, mas o complemento fiscal do contrato não se aplica a
    /// ele — a natureza é a que o operador escolheu e o texto das informações complementares é o do próprio documento.
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement, false)]
    [InlineData(SalesInvoiceType.FiscalReturn, true)]
    public async Task Fiscal_only_documents_keep_the_operators_usage_and_text(SalesInvoiceType type, bool nfeReturn)
    {
        var contract = await SeedAsync(complement: Complete(usage: 3, condition: 11, info: "TEXTO DO CONTRATO"));
        var (invoice, item) = Invoice(contract.Key, type, nfeReturn);
        invoice.TaxPayerComments = "TEXTO DO OPERADOR";

        await Applier("STANDALONE").ApplyToDocumentAsync(invoice);
        await Applier("STANDALONE").ApplyToLineAsync(invoice, item);
        await Applier("STANDALONE").ApplyToHeaderAsync(invoice);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
        Assert.Equal("TEXTO DO OPERADOR", invoice.TaxPayerComments);
        Assert.Null(item.CustomerOrderNumber);
    }

    [Fact]
    public async Task Line_without_contract_changes_nothing()
    {
        await SeedAsync();
        var (invoice, item) = Invoice(contractKey: null);

        await Applier().ApplyToDocumentAsync(invoice);
        await Applier().ApplyToLineAsync(invoice, item);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
    }

    [Fact]
    public async Task Line_path_overwrites_the_condition_when_no_other_contract_is_stored()
    {
        var contract = await SeedAsync(complement: Complete(condition: 11));

        // Cabeçalho vazio: recebe a condição do complemento.
        var (empty, emptyItem) = Invoice(contract.Key);
        empty.PaymentConditionCode = null;
        await Applier().ApplyToLineAsync(empty, emptyItem);
        Assert.Equal(11, empty.PaymentConditionCode);
        Assert.Equal(3, emptyItem.UsageCode);
        Assert.Equal("PED-123", emptyItem.CustomerOrderNumber);

        // Condição diferente no cabeçalho e nenhuma outra linha de contrato gravada: o complemento sobrescreve (D6).
        var (other, otherItem) = Invoice(contract.Key);
        other.PaymentConditionCode = 5;
        await Applier().ApplyToLineAsync(other, otherItem);
        Assert.Equal(11, other.PaymentConditionCode);
    }

    [Fact]
    public async Task Line_path_refuses_when_another_stored_contract_line_has_a_different_condition()
    {
        var first = await SeedAsync(complement: Complete(condition: 11));
        var second = await SeedAsync(code: "CT0002", complement: Complete(condition: 12));
        var (invoice, _) = Invoice(first.Key);
        _db.Context.SalesInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        // Nova linha do segundo contrato, ainda não gravada.
        var newItem = SalesContractsAllocationTestSupport.NewItem(invoice, second.Key, releaseKey: null, 50m);
        invoice.Items.Remove(newItem);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier().ApplyToLineAsync(invoice, newItem));

        Assert.Equal("Os contratos deste documento têm condições de pagamento diferentes no complemento fiscal.", e.Message);
    }

    [Fact]
    public async Task Line_path_accepts_another_stored_contract_line_with_the_same_condition()
    {
        var first = await SeedAsync(complement: Complete(condition: 11));
        var second = await SeedAsync(code: "CT0002", complement: Complete(condition: 11));
        var (invoice, _) = Invoice(first.Key);
        _db.Context.SalesInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var newItem = SalesContractsAllocationTestSupport.NewItem(invoice, second.Key, releaseKey: null, 50m);
        invoice.Items.Remove(newItem);
        invoice.PaymentConditionCode = 5;

        await Applier().ApplyToLineAsync(invoice, newItem);

        Assert.Equal(11, invoice.PaymentConditionCode);
    }

    [Fact]
    public async Task Contract_text_is_accepted_when_the_total_fits_in_5000_characters()
    {
        var contract = await SeedAsync(complement: Complete(info: new string('a', 600)));
        var (invoice, _) = Invoice(contract.Key);
        invoice.TaxPayerComments = new string('b', 500);

        await Applier().ApplyToDocumentAsync(invoice);

        Assert.Equal(600 + 3 + 500, invoice.TaxPayerComments!.Length);
    }

    [Fact]
    public async Task Contract_text_over_5000_characters_combined_is_refused()
    {
        var contract = await SeedAsync(complement: Complete(info: new string('a', 2000)));
        var (invoice, _) = Invoice(contract.Key);
        invoice.TaxPayerComments = new string('b', 3000);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier().ApplyToDocumentAsync(invoice));

        Assert.Equal(
            "As informações adicionais do documento passariam de 5000 caracteres com o texto do complemento fiscal do contrato CT0001. Reduza o texto.",
            e.Message);
    }

    [Fact]
    public async Task Line_path_refuses_a_contract_without_complement()
    {
        var contract = await SeedAsync(code: "CT0099");
        var (invoice, item) = Invoice(contract.Key);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier().ApplyToLineAsync(invoice, item));

        Assert.Contains("CT0099", e.Message);
    }

    // --- GAC-1226 Parte B: em SAPB1 o complemento vale só para o documento de carga, em filial vinculada ao SAP ---

    private async Task LinkBranchToSapAsync()
    {
        var branch = _db.Context.Branchs.Single();
        branch.SapNfSequenceCode = 44;
        branch.SapWarehouseCode = "02";
        await _db.SaveChangesAsync();
    }

    private static (SalesInvoice Invoice, SalesInvoiceItem Item) LoadInvoice(
        Guid contractKey, TaxDocumentKind kind = TaxDocumentKind.Nfe, bool onLoad = true)
    {
        var (invoice, item) = Invoice(contractKey);
        invoice.ShipmentLoadKey = onLoad ? Guid.NewGuid() : null;
        invoice.TaxDocumentKind = kind;
        return (invoice, item);
    }

    [Fact]
    public async Task Sapb1_load_document_in_a_linked_branch_takes_usage_and_condition_from_the_contract()
    {
        // Código de condição do SAP: -1 ("À Vista") é válido e não pode ser tratado como ausente.
        var contract = await SeedAsync(complement: Complete(usage: 70, condition: -1));
        await LinkBranchToSapAsync();
        var (invoice, item) = LoadInvoice(contract.Key);

        await Applier("SAPB1").ApplyToDocumentAsync(invoice);

        Assert.Equal(70, item.UsageCode);
        Assert.Equal(-1, invoice.PaymentConditionCode);
    }

    [Fact]
    public async Task Sapb1_contract_without_complement_refuses_the_load_document()
    {
        var contract = await SeedAsync(code: "CT0042");
        await LinkBranchToSapAsync();
        var (invoice, _) = LoadInvoice(contract.Key);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Applier("SAPB1").ApplyToDocumentAsync(invoice));

        Assert.Equal(
            "O contrato CT0042 não tem complemento fiscal com natureza de operação e condição de pagamento. Peça ao fiscal para completá-lo.",
            e.Message);
    }

    [Fact]
    public async Task Sapb1_loose_document_is_not_touched()
    {
        var contract = await SeedAsync();
        await LinkBranchToSapAsync();
        var (invoice, item) = LoadInvoice(contract.Key, onLoad: false);

        await Applier("SAPB1").ApplyToDocumentAsync(invoice);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
    }

    [Fact]
    public async Task Sapb1_other_kind_document_is_not_touched()
    {
        var contract = await SeedAsync();
        await LinkBranchToSapAsync();
        var (invoice, item) = LoadInvoice(contract.Key, TaxDocumentKind.Other);

        await Applier("SAPB1").ApplyToDocumentAsync(invoice);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
    }

    [Fact]
    public async Task Sapb1_unlinked_branch_is_not_touched()
    {
        var contract = await SeedAsync(); // filial com o interruptor, mas sem sequência/depósito do SAP
        var (invoice, item) = LoadInvoice(contract.Key);

        await Applier("SAPB1").ApplyToDocumentAsync(invoice);

        Assert.Equal(2, item.UsageCode);
        Assert.Equal(5, invoice.PaymentConditionCode);
    }
}
