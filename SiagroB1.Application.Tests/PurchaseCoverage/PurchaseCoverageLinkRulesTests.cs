using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.PurchaseCoverage;

public class PurchaseCoverageLinkRulesTests
{
    private static Task EnsureAsync(PurchaseCoverageSeed seed, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        PurchaseContract contract, StorageTransaction? tx, decimal kg, decimal amount, Guid? ignore = null)
    {
        var request = new PurchaseCoverageLinkRequest(line.Key!.Value, contract.Key, tx?.Key, kg, amount);
        return PurchaseCoverageLinkRules.EnsureAsync(seed.Db.Context, invoice, line, request, seed.Settings,
            ignore is { } key ? [key] : null);
    }

    private static async Task<string> RefusalAsync(Task action) => (await Assert.ThrowsAsync<DefaultException>(() => action)).Message;

    [Fact]
    public async Task Whole_line_on_the_allocated_contract_passes()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);

        await EnsureAsync(seed, invoice, line, seed.Contract1, tx, 30_000m, 60_000m);
    }

    [Fact]
    public async Task Transaction_allocated_in_another_contract_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract2, tx, 1_000m, 2_000m));

        Assert.Equal($"O romaneio {tx.Code} não está alocado no contrato PC-2.", message);
    }

    [Fact]
    public async Task Contract_of_another_supplier_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await seed.Db.Context.BusinessPartners.AddAsync(new BusinessPartner { CardCode = "F0002", CardName = "Outro", TaxId = "98765432100", CardType = "S" });
        await seed.Db.SaveChangesAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(cardCode: "F0002");

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 1_000m, 2_000m));

        Assert.Equal("O contrato PC-1 é de outro fornecedor.", message);
    }

    [Fact]
    public async Task Contract_of_another_registration_of_the_same_owner_passes()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        await seed.Db.Context.BusinessPartners.AddAsync(new BusinessPartner { CardCode = "F0003", CardName = "Mesma pessoa", TaxId = "123.456.789-01", CardType = "S" });
        await seed.Db.SaveChangesAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(cardCode: "F0003");

        await EnsureAsync(seed, invoice, line, seed.Contract1, null, 1_000m, 2_000m);
    }

    [Fact]
    public async Task Contract_not_approved_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        seed.Contract1.Status = ContractStatus.Draft;
        await seed.Db.SaveChangesAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 1_000m, 2_000m));

        Assert.Equal("O contrato PC-1 não está aprovado.", message);
    }

    [Fact]
    public async Task Different_product_is_refused_when_the_same_item_is_required()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync(requireSameItem: true);
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(itemCode: "MILHO");

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 1_000m, 2_000m));

        Assert.Equal(
            $"O produto da NF {invoice.TaxDocumentNumber}-1 (MILHO) difere do produto do contrato PC-1 (SOJA).", message);
    }

    [Fact]
    public async Task Different_product_passes_when_the_same_item_is_not_required()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync(requireSameItem: false);
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(itemCode: "MILHO");

        await EnsureAsync(seed, invoice, line, seed.Contract1, null, 1_000m, 2_000m);
    }

    [Fact]
    public async Task Link_over_the_line_balance_is_refused_with_the_available_balance()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m);

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 10_000.5m, 20_001m));

        Assert.Equal("O vínculo passa do saldo da NF. Disponível: 10.000,000 kg e R$ 20.000,00.", message);
    }

    [Fact]
    public async Task Coverage_plan_counts_against_the_ceiling()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddPlanAsync(line, seed.Contract1, 5_000m, 10_000m);

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 25_001m, 50_002m));

        Assert.Equal("O vínculo passa do saldo da NF. Disponível: 25.000,000 kg e R$ 50.000,00.", message);
    }

    [Fact]
    public async Task Reversed_link_does_not_count()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        await seed.AddLinkAsync(line, seed.Contract1, 20_000m, 40_000m, status: FiscalCoverageStatus.Reversed);

        await EnsureAsync(seed, invoice, line, seed.Contract1, null, 30_000m, 60_000m);
    }

    [Fact]
    public async Task Ignored_link_does_not_count()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var replaced = await seed.AddLinkAsync(line, seed.Contract1, 30_000m, 60_000m);

        await EnsureAsync(seed, invoice, line, seed.Contract1, null, 30_000m, 60_000m, ignore: replaced.Key);
    }

    [Fact]
    public async Task Contract_only_link_does_not_check_allocation()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();

        await EnsureAsync(seed, invoice, line, seed.Contract2, null, 30_000m, 60_000m);
    }

    [Fact]
    public async Task Amount_out_of_proportion_is_refused_with_the_proportional_message()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 10_000m, 25_000m));

        Assert.Equal("O valor informado (R$ 25.000,00) não corresponde a 10.000 kg desta linha. Esperado: R$ 20.000,00.", message);
    }

    [Fact]
    public async Task Unit_without_a_kg_factor_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(500m, "SC60");

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, null, 1_000m, 1m));

        Assert.Equal("O produto SOJA não tem conversão de SC60 para kg. Cadastre o fator no complemento do produto.", message);
    }

    [Fact]
    public async Task Transaction_of_the_wrong_sense_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, type: StorageTransactionType.PurchaseReturn);

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, tx, 1_000m, 2_000m));

        Assert.StartsWith("NF de devolução só se vincula a Dev.Compra", message);
    }

    [Fact]
    public async Task Cancelled_transaction_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1);
        tx.TransactionStatus = StorageTransactionsStatus.Cancelled;
        await seed.Db.SaveChangesAsync();

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, tx, 1_000m, 2_000m));

        Assert.Equal($"O romaneio {tx.Code} está cancelado.", message);
    }

    [Fact]
    public async Task Transaction_of_another_product_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync(requireSameItem: false);
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(itemCode: "MILHO");
        var tx = await seed.AddTransactionAsync(seed.Contract1);

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, tx, 1_000m, 2_000m));

        Assert.Equal($"O produto da NF {invoice.TaxDocumentNumber}-1 (MILHO) difere do produto do romaneio {tx.Code} (SOJA).", message);
    }

    [Fact]
    public async Task Change_return_transaction_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync(type: PurchaseInvoiceType.Return);
        var tx = await seed.AddTransactionAsync(seed.Contract1, type: StorageTransactionType.PurchaseReturn);
        tx.PurchaseTransactionChangeKey = Guid.NewGuid();
        await seed.Db.SaveChangesAsync();

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, tx, 1_000m, 2_000m));

        Assert.Equal("Estorno de troca de fornecedor/armazém não recebe nota fiscal.", message);
    }

    [Fact]
    public async Task Non_purchase_transaction_type_is_refused()
    {
        var seed = await PurchaseCoverageSeed.CreateAsync();
        var (invoice, line) = await seed.AddThirdPartyInvoiceAsync();
        var tx = await seed.AddTransactionAsync(seed.Contract1, type: StorageTransactionType.Shipment);

        var message = await RefusalAsync(EnsureAsync(seed, invoice, line, seed.Contract1, tx, 1_000m, 2_000m));

        Assert.Equal($"O romaneio {tx.Code} não é romaneio de compra (Compra, Dev.Compra, Compl.Qtd., Quebra ou Sobra Descarga).", message);
    }
}
