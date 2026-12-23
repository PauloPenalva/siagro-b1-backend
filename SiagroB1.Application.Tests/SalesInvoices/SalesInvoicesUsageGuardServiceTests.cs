using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Obrigatoriedade condicional dirigida pela natureza de operação. A tela some com o campo;
/// quem garante é o serviço.
/// </summary>
public class SalesInvoicesUsageGuardServiceTests
{
    private static UsageService Usages(UnitOfWork db) =>
        new(db, NullLogger<UsageService>.Instance);

    private static async Task<int> SeedUsageAsync(
        UnitOfWork db,
        bool requiresContract = false,
        bool requiresQuantity = true,
        bool requiresWeight = false,
        bool inactive = false,
        ContractValueEffect value = ContractValueEffect.None)
    {
        var created = await Usages(db).CreateAsync(new UsageModel
        {
            Name = "Natureza de teste",
            CfopOutgoingInState = "5102",
            CfopOutgoingOutState = "6102",
            RequiresContract = requiresContract,
            RequiresQuantity = requiresQuantity,
            RequiresWeight = requiresWeight,
            ContractValueEffect = value,
            Inactive = inactive,
        });

        return created.Code;
    }

    private static async Task<int> SeedDefaultUsageAsync(UnitOfWork db)
    {
        var created = await Usages(db).CreateAsync(new UsageModel
        {
            Name = "Venda de grãos",
            CfopOutgoingInState = "5102",
            CfopOutgoingOutState = "6102",
            ContractBalanceEffect = ContractBalanceEffect.Consume,
            RequiresContract = true,
            RequiresQuantity = true,
            RequiresWeight = false,
            IsDefault = true,
        });

        return created.Code;
    }

    private static SalesInvoice Invoice(
        int? usageCode,
        decimal quantity = 100m,
        Guid? contractKey = null,
        decimal grossWeight = 0m,
        decimal netWeight = 0m) => new()
        {
            Key = Guid.NewGuid(),
            CardCode = "C0001",
            GrossWeight = grossWeight,
            NetWeight = netWeight,
            Items =
            [
                new SalesInvoiceItem
                {
                    Key = Guid.NewGuid(),
                    ItemCode = "SOJA",
                    UnitOfMeasureCode = "KG",
                    Quantity = quantity,
                    UnitPrice = 2.5m,
                    SalesContractKey = contractKey,
                    // A natureza é da LINHA.
                    UsageCode = usageCode,
                }
            ],
        };

    /// <summary>Romaneio mínimo: só existe para marcar o documento como vindo de romaneio.</summary>
    private static StorageTransaction Transaction() => new()
    {
        Key = Guid.NewGuid(),
        CardCode = "C0001",
        ItemCode = "SOJA",
        UnitOfMeasureCode = "KG",
        WarehouseCode = "01",
    };

    private static SalesInvoicesUsageGuardService Service(UnitOfWork db) =>
        new(Usages(db));

    /// <summary>
    /// Natureza NÃO é obrigatória: sem natureza na linha e sem natureza padrão na base, a
    /// linha fica de fora do resultado e nasce sem natureza e sem CFOP. É o que permite o
    /// retorno de documento de saída, cuja cópia chega aqui com as linhas sem natureza.
    /// </summary>
    [Fact]
    public async Task Invoice_without_usage_and_without_default_resolves_no_usage()
    {
        var db = TestDb.CreateUnitOfWork();

        var resolved = await Service(db).ValidateAsync(Invoice(usageCode: null));

        Assert.Empty(resolved);
    }

    [Fact]
    public async Task Inactive_usage_fails()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, inactive: true);

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(Invoice(usageCode)));
    }

    [Fact]
    public async Task Price_complement_without_weight_and_without_quantity_passes()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db,
            requiresContract: true,
            requiresQuantity: false,
            requiresWeight: false,
            value: ContractValueEffect.Add);

        var usage = (await Service(db).ValidateAsync(
            Invoice(usageCode, quantity: 0m, contractKey: Guid.NewGuid()))).Single().Usage;

        Assert.Equal(ContractValueEffect.Add, usage.ContractValueEffect);
    }

    [Fact]
    public async Task Loss_adjustment_without_quantity_fails()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresQuantity: true);

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(Invoice(usageCode, quantity: 0m)));
    }

    [Fact]
    public async Task Invoice_without_contract_passes_when_not_required()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresContract: false);

        var usage = (await Service(db).ValidateAsync(Invoice(usageCode))).Single().Usage;

        Assert.False(usage.RequiresContract);
    }

    [Fact]
    public async Task Invoice_without_contract_fails_when_required()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresContract: true);

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(Invoice(usageCode)));
    }

    /// <summary>
    /// E2E D1 (GAC-1226 parte A): a exigência de contrato continua valendo para todo documento que não é só fiscal, com a
    /// mesma mensagem.
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Normal)]
    [InlineData(SalesInvoiceType.Return)]
    public async Task Document_that_is_not_fiscal_only_without_contract_is_refused_with_the_usage_message(
        SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresContract: true);
        var invoice = Invoice(usageCode);
        invoice.InvoiceType = type;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(db).ValidateAsync(invoice));

        Assert.Equal("Natureza de operação Natureza de teste exige contrato de venda no item SOJA.", e.Message);
    }

    /// <summary>
    /// E2E D1 (GAC-1226 parte A, spec §5.1): o complemento e a devolução fiscal nascem com a linha SEM contrato — o vínculo
    /// com o contrato é o rateio (FISCAL_COVERAGE_LINKS). A natureza herdada da NF citada (ou escolhida) que exige contrato
    /// não os recusa.
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Fiscal_only_document_is_exempt_from_the_contract_requirement(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresContract: true);
        var invoice = Invoice(usageCode);
        invoice.InvoiceType = type;

        var usage = (await Service(db).ValidateAsync(invoice)).Single().Usage;

        Assert.True(usage.RequiresContract);
    }

    /// <summary>Contrato e peso são dispensados no ajuste fiscal; natureza inativa segue recusando.</summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Fiscal_only_document_keeps_the_other_usage_rules(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var inactive = Invoice(await SeedUsageAsync(db, requiresContract: true, inactive: true));
        inactive.InvoiceType = type;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(db).ValidateAsync(inactive));
        Assert.Equal("Natureza de operação Natureza de teste está inativa.", e.Message);
    }

    /// <summary>
    /// E2E D1, ruling 2a (GAC-1226 parte A, spec §6): o complemento não leva peso (pesos zero no TaxExtension do esboço), e
    /// a devolução fiscal é simbólica. A natureza que exige peso não recusa o ajuste fiscal — pelo TIPO do documento, mesmo
    /// com peso zero (a devolução fiscal costuma ter peso pelo fator de kg, mas a dispensa não depende disso).
    /// </summary>
    [Theory]
    [InlineData(SalesInvoiceType.Complement)]
    [InlineData(SalesInvoiceType.FiscalReturn)]
    public async Task Fiscal_only_document_is_exempt_from_the_weight_requirement(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = Invoice(await SeedUsageAsync(db, requiresWeight: true));
        invoice.InvoiceType = type;

        var usage = (await Service(db).ValidateAsync(invoice)).Single().Usage;

        Assert.True(usage.RequiresWeight);
        Assert.Equal((0m, 0m), (invoice.GrossWeight, invoice.NetWeight));
    }

    /// <summary>Regressão do ruling 2a: fora do ajuste fiscal, a exigência de peso segue com a mesma mensagem.</summary>
    [Theory]
    [InlineData(SalesInvoiceType.Normal)]
    [InlineData(SalesInvoiceType.Return)]
    public async Task Document_that_is_not_fiscal_only_without_weight_is_refused_with_the_usage_message(SalesInvoiceType type)
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = Invoice(await SeedUsageAsync(db, requiresWeight: true));
        invoice.InvoiceType = type;

        var e = await Assert.ThrowsAsync<DefaultException>(() => Service(db).ValidateAsync(invoice));

        Assert.Equal("Natureza de operação Natureza de teste exige peso bruto e peso líquido.", e.Message);
    }

    [Fact]
    public async Task Invoice_without_weight_fails_when_required()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresWeight: true);

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(Invoice(usageCode)));
    }

    [Fact]
    public async Task Shipment_billing_without_usage_falls_back_to_the_default_usage()
    {
        var db = TestDb.CreateUnitOfWork();
        await SeedUsageAsync(db);
        var defaultCode = await SeedDefaultUsageAsync(db);

        // A natureza padrão exige contrato, como o faturamento de romaneio já exige hoje.
        var invoice = Invoice(usageCode: null, contractKey: Guid.NewGuid());
        invoice.SalesTransactions.Add(Transaction());

        var usage = (await Service(db).ValidateAsync(invoice)).Single().Usage;

        Assert.Equal(defaultCode, usage.Code);
        Assert.Equal(defaultCode, invoice.Items.Single().UsageCode);
    }

    /// <summary>
    /// Sem natureza padrão, o faturamento de romaneio segue — e a linha nasce SEM natureza.
    ///
    /// É o retrato do modo SAPB1: as naturezas vêm do OUSG e o efeito mora em USAGE_EFFECTS,
    /// tabela do Siagro que nasce vazia, então nenhuma é padrão. Recusar aqui travava a tela
    /// de Faturamento de Expedição inteira numa base recém-implantada. Pode ser tolerado
    /// porque o consumo do contrato nesse caminho vem da ORIGEM do documento, não do efeito
    /// da natureza — o que fica em branco é só metadado fiscal.
    /// </summary>
    [Fact]
    public async Task Shipment_billing_without_default_usage_resolves_no_usage()
    {
        var db = TestDb.CreateUnitOfWork();
        await SeedUsageAsync(db);

        var invoice = Invoice(usageCode: null);
        invoice.SalesTransactions.Add(Transaction());

        var resolved = await Service(db).ValidateAsync(invoice);

        Assert.Empty(resolved);
        Assert.Null(invoice.Items.Single().UsageCode);
    }

    /// <summary>
    /// A tolerância é da linha SEM natureza, não do documento de romaneio inteiro: linha com
    /// natureza explícita continua validada, mesmo vindo de romaneio.
    /// </summary>
    [Fact]
    public async Task Shipment_billing_still_validates_an_explicit_usage()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresContract: true);

        var invoice = Invoice(usageCode);
        invoice.SalesTransactions.Add(Transaction());

        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(invoice));
    }

    /// <summary>
    /// A natureza padrão vale também FORA do romaneio — documento avulso e retorno de
    /// documento de saída chegam aqui sem romaneio e sem natureza na linha.
    /// </summary>
    [Fact]
    public async Task Standalone_invoice_falls_back_to_the_default_usage()
    {
        var db = TestDb.CreateUnitOfWork();
        var defaultCode = await SeedDefaultUsageAsync(db);

        var invoice = Invoice(usageCode: null, contractKey: Guid.NewGuid());

        var usage = (await Service(db).ValidateAsync(invoice)).Single().Usage;

        Assert.Equal(defaultCode, usage.Code);
        Assert.Equal(defaultCode, invoice.Items.Single().UsageCode);
    }

    [Fact]
    public async Task Marking_a_usage_as_default_clears_the_previous_one()
    {
        var db = TestDb.CreateUnitOfWork();
        var first = await SeedDefaultUsageAsync(db);
        var second = await SeedDefaultUsageAsync(db);

        var all = (await Usages(db).GetAllAsync()).ToList();

        Assert.Single(all, u => u.IsDefault);
        Assert.Equal(second, all.Single(u => u.IsDefault).Code);
        Assert.False(all.Single(u => u.Code == first).IsDefault);
    }

    [Fact]
    public async Task Invoice_with_weight_passes_when_required()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db, requiresWeight: true);

        var usage = (await Service(db).ValidateAsync(
            Invoice(usageCode, grossWeight: 1000m, netWeight: 990m))).Single().Usage;

        Assert.True(usage.RequiresWeight);
    }

    /// <summary>
    /// Natureza sem linha de efeito é BARRADA, e não tratada como "não altera nada". É o caso
    /// de toda natureza recém-chegada do OUSG em modo SAPB1.
    /// </summary>
    [Fact]
    public async Task Usage_without_configured_effects_is_rejected()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedUsageAsync(db);

        // Some com a linha de efeito, deixando só a identidade — o que o OUSG entrega.
        db.Context.UsageEffects.RemoveRange(db.Context.UsageEffects);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(Invoice(usageCode)));

        Assert.Contains("sem efeito configurado", ex.Message);
    }

    /// <summary>
    /// A natureza é de LINHA: um documento pode misturar. Cada item é validado contra a SUA
    /// natureza, e o peso — que é do cabeçalho — é exigido se QUALQUER linha exigir.
    /// </summary>
    [Fact]
    public async Task Each_line_is_validated_against_its_own_usage()
    {
        var db = TestDb.CreateUnitOfWork();
        var lenient = await SeedUsageAsync(db, requiresContract: false);
        var strict = await SeedUsageAsync(db, requiresContract: true);

        var invoice = Invoice(lenient);
        invoice.Items.Add(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(),
            ItemCode = "MILHO",
            UnitOfMeasureCode = "KG",
            Quantity = 50m,
            UnitPrice = 1m,
            SalesContractKey = null,
            UsageCode = strict,
        });

        // A primeira linha passaria sozinha; a segunda exige contrato e não tem.
        await Assert.ThrowsAsync<DefaultException>(() =>
            Service(db).ValidateAsync(invoice));
    }

    // --- GAC-1226 Parte B: documento de carga que entra no fluxo de NF-e em SAPB1 aceita natureza sem efeito (OUSG) ---

    private static SalesInvoicesUsageGuardService ServiceIn(UnitOfWork db, string erp) =>
        new(Usages(db), TaxTestServices.Config(erp), TaxTestServices.IssuanceGate(db, erp));

    private static async Task<int> SeedEffectlessUsageAsync(UnitOfWork db, bool linkedBranch = true)
    {
        db.Context.Branchs.Add(new Branch
        {
            Code = "01", BranchName = "MATRIZ", StateCode = "SP", TaxRegime = TaxRegime.Normal, IssuesNfe = true,
            SapNfSequenceCode = linkedBranch ? 44 : null, SapWarehouseCode = linkedBranch ? "02" : null,
        });
        var usageCode = await SeedUsageAsync(db);
        db.Context.UsageEffects.RemoveRange(db.Context.UsageEffects);
        await db.SaveChangesAsync();
        return usageCode;
    }

    private static SalesInvoice LoadInvoice(int usageCode, TaxDocumentKind kind = TaxDocumentKind.Nfe)
    {
        var invoice = Invoice(usageCode);
        invoice.BranchCode = "01";
        invoice.ShipmentLoadKey = Guid.NewGuid();
        invoice.TaxDocumentKind = kind;
        return invoice;
    }

    [Fact]
    public async Task Sapb1_load_document_accepts_a_usage_without_configured_effects()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedEffectlessUsageAsync(db);

        var resolved = await ServiceIn(db, "SAPB1").ValidateAsync(LoadInvoice(usageCode));

        Assert.Single(resolved);
    }

    [Fact]
    public async Task Sapb1_load_document_in_an_unlinked_branch_still_requires_configured_effects()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedEffectlessUsageAsync(db, linkedBranch: false);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            ServiceIn(db, "SAPB1").ValidateAsync(LoadInvoice(usageCode)));

        Assert.Contains("sem efeito configurado", ex.Message);
    }

    [Fact]
    public async Task Sapb1_load_document_of_kind_other_still_requires_configured_effects()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedEffectlessUsageAsync(db);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            ServiceIn(db, "SAPB1").ValidateAsync(LoadInvoice(usageCode, TaxDocumentKind.Other)));

        Assert.Contains("sem efeito configurado", ex.Message);
    }

    [Fact]
    public async Task Sapb1_loose_document_still_requires_configured_effects()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedEffectlessUsageAsync(db);
        var invoice = Invoice(usageCode);
        invoice.BranchCode = "01";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => ServiceIn(db, "SAPB1").ValidateAsync(invoice));

        Assert.Contains("sem efeito configurado", ex.Message);
    }

    [Fact]
    public async Task Standalone_load_document_still_requires_configured_effects()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedEffectlessUsageAsync(db);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            ServiceIn(db, "STANDALONE").ValidateAsync(LoadInvoice(usageCode)));

        Assert.Contains("sem efeito configurado", ex.Message);
    }

    [Fact]
    public async Task Sapb1_load_document_without_the_gate_has_no_exemption()
    {
        var db = TestDb.CreateUnitOfWork();
        var usageCode = await SeedEffectlessUsageAsync(db);

        var ex = await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesUsageGuardService(Usages(db), TaxTestServices.Config("SAPB1")).ValidateAsync(LoadInvoice(usageCode)));

        Assert.Contains("sem efeito configurado", ex.Message);
    }
}
