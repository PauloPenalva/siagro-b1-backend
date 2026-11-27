using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.Financials;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentBilling;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// Faturamento POR CARGA, com emissão parcial. A carga é o pivô: a nota aponta a carga e
/// nunca escreve <c>SalesTransactions</c>.
/// </summary>
public class ShipmentLoadBillingServiceTests
{
    private const string CardCode = "C0001";
    private const string Carrier = "F004702";

    private readonly UnitOfWork _db = TestDb.CreateUnitOfWork();

    private static IBusinessPartnerService Partners() =>
        new FakeBusinessPartnerService(
            names: new Dictionary<string, string> { [CardCode] = "CLIENTE TESTE" },
            states: new Dictionary<string, string> { [CardCode] = "RS" });

    private ShipmentBillingCreateSalesInvoiceService Service(string complementErp = "SAPB1",
        FinancialDocumentsSalesFirmSyncService? salesFirmSync = null, string? accountingErp = null,
        string? erpMode = null, string? remarksErp = null)
    {
        var usages = new UsageService(_db, NullLogger<UsageService>.Instance);
        var partners = Partners();

        return new ShipmentBillingCreateSalesInvoiceService(
            _db,
            new SalesInvoicesCreateService(
                _db,
                partners,
                new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA EM GRAOS" }),
                new FakeDocNumberSequenceService(),
                new SalesInvoicesUsageGuardService(usages),
                new SalesInvoicesCfopResolveService(_db, usages, partners),
                TaxTestServices.InactiveApply(_db),
                TaxTestServices.FiscalComplement(_db, complementErp), NullLogger<SalesInvoicesCreateService>.Instance,
                accountingErp is null ? null : new Services.Accounting.AccountingAssignmentValidator(_db, Accounting.AccountingTestData.Config(accountingErp)),
                accountingErp is null ? null : new Services.Accounting.AccountingAssignmentDefaultsResolver(_db, Accounting.AccountingTestData.Config(accountingErp))),
            new ShipmentBillingTransactionGuardService(_db.Context),
            new SalesShipmentReleaseMovementGuardService(_db.Context),
            new SalesShipmentReleasesRecalculateShippedService(_db.Context),
            new SalesContractsAllocationCreateService(
                _db, new SalesContractsFixedVolumeService(_db.Context)),
            new ShipmentLoadsBillingGuardService(_db.Context),
            new ShipmentLoadsRecalculateInvoicedService(_db, new ShipmentLoadsChangeLogService(_db.Context)),
            new ShipmentLoadsMovementLogService(_db.Context),
            NullLogger<ShipmentBillingCreateSalesInvoiceService>.Instance,
            salesFirmSync,
            configuration: erpMode is null ? null : Accounting.AccountingTestData.Config(erpMode),
            loadRemarks: remarksErp is null ? null : new SalesInvoiceLoadRemarksService(
                _db, TaxTestServices.IssuanceGate(_db, remarksErp), RemarksPartners(),
                new FakeWarehouseService(new Dictionary<string, string> { ["ARM01"] = "ARMAZEM CENTRAL" })));
    }

    private static IBusinessPartnerService RemarksPartners() => new FakeBusinessPartnerService(
        names: new Dictionary<string, string> { [CardCode] = "CLIENTE TESTE", ["D0001"] = "TERMINAL XYZ" },
        states: new Dictionary<string, string> { [CardCode] = "RS" },
        addresses: new Dictionary<string, List<AddressModel>>
        {
            ["D0001"] =
            [
                new AddressModel
                {
                    CardCode = "D0001", AddressName = "A", AdresType = "S", Street = "ROD BR 277", StreetNumber = "KM 10",
                    City = "PARANAGUA", State = "PR",
                },
            ],
        },
        taxIds: new Dictionary<string, string> { ["D0001"] = "12345678000190" });

    /// <summary>
    /// Filial que emite NF-e (nos dois modos), contrato com complemento fiscal e a carga com motorista, reboque e
    /// armazém — o que o bloco de observações precisa para sair completo.
    /// </summary>
    private async Task SeedRemarksScenarioAsync(
        ShipmentLoad load, SalesContract contract, bool sapb1 = false, string? contractText = "BASE LEGAL X")
    {
        var branch = await _db.Context.Branchs.SingleAsync();
        branch.IssuesNfe = true;
        if (sapb1)
        {
            branch.SapNfSequenceCode = 44;
            branch.SapWarehouseCode = "02";
        }

        var usage = await new UsageService(_db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = "Venda", Direction = UsageDirection.Outgoing, CfopOutgoingInState = "5102", CfopOutgoingOutState = "6102",
        });
        _db.Context.SalesContractFiscalComplements.Add(new SalesContractFiscalComplement
        {
            SalesContractKey = contract.Key, UsageCode = usage.Code, PaymentConditionCode = 1, AdditionalInfo = contractText,
        });
        _db.Context.TruckDrivers.Add(new TruckDriver
        {
            Code = "M001", Name = "JOAO DA SILVA", Document = "12345678901", Phone = "1", LicenseNumber = "9876543210",
        });

        load.TruckDriverCode = "M001";
        load.TrailerPlates = "AAA1B23/CCC4D56";
        load.WarehouseCode = "ARM01";
        await _db.SaveChangesAsync();
    }

    private const string ExpectedBlock =
        "LOCAL DE ENTREGA: TERMINAL XYZ, CNPJ 12345678000190, ROD BR 277, KM 10, PARANAGUA/PR | " +
        "MOTORISTA: JOAO DA SILVA, CPF 12345678901, CNH 9876543210 | PLACA REBOQUE: AAA1B23/CCC4D56 | " +
        "LOCAL DE CARREGAMENTO: ARMAZEM CENTRAL";

    private static SalesInvoice WithDelivery(SalesInvoice invoice, string? operatorText)
    {
        invoice.DeliveryCardCode = "D0001";
        invoice.TaxPayerComments = operatorText;
        return invoice;
    }

    [Fact]
    public async Task Billing_in_an_issuing_standalone_branch_appends_the_load_block()
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedRemarksScenarioAsync(load, contract);
        var invoice = WithDelivery(InvoiceFor(load, contract, release, 40_000m), "texto do operador");

        await Service("STANDALONE", remarksErp: "STANDALONE").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("BASE LEGAL X | texto do operador | " + ExpectedBlock, saved.TaxPayerComments);
    }

    [Fact]
    public async Task Sapb1_linked_branch_appends_the_load_block()
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedRemarksScenarioAsync(load, contract, sapb1: true);
        var invoice = WithDelivery(InvoiceFor(load, contract, release, 40_000m), "texto do operador");

        await Service("SAPB1", erpMode: "SAPB1", remarksErp: "SAPB1").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("BASE LEGAL X | texto do operador | " + ExpectedBlock, saved.TaxPayerComments);
    }

    [Fact]
    public async Task Billing_without_delivery_partner_omits_the_delivery_part_and_falls_back_to_the_driver_snapshot()
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedRemarksScenarioAsync(load, contract, contractText: null);
        _db.Context.TruckDrivers.RemoveRange(_db.Context.TruckDrivers);
        load.TruckDriverName = "MARIA";
        load.TrailerPlates = null;
        await _db.SaveChangesAsync();

        await Service("STANDALONE", remarksErp: "STANDALONE").ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("MOTORISTA: MARIA | LOCAL DE CARREGAMENTO: ARMAZEM CENTRAL", saved.TaxPayerComments);
    }

    [Fact]
    public async Task Billing_over_5000_characters_is_refused_without_writing_anything()
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedRemarksScenarioAsync(load, contract);
        var invoice = WithDelivery(InvoiceFor(load, contract, release, 40_000m), new string('A', 4_950));

        var e = await Assert.ThrowsAsync<DefaultException>(
            () => Service("STANDALONE", remarksErp: "STANDALONE").ExecuteAsync(invoice, "tester"));

        Assert.Contains("5000 caracteres", e.Message);
        Assert.Equal(0, await _db.Context.SalesInvoices.CountAsync());
        Assert.Equal(0, await _db.Context.ShipmentLoadMovements.CountAsync());
        Assert.Equal(0m, (await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).InvoicedQuantity);
    }

    [Fact]
    public async Task Other_kind_document_keeps_the_text()
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedRemarksScenarioAsync(load, contract);
        var invoice = WithDelivery(InvoiceFor(load, contract, release, 40_000m), "texto do operador");
        invoice.TaxDocumentKind = TaxDocumentKind.Other;

        await Service("STANDALONE", remarksErp: "STANDALONE").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("MOTORISTA", saved.TaxPayerComments);
        Assert.DoesNotContain("LOCAL DE ENTREGA", saved.TaxPayerComments);
    }

    [Fact]
    public async Task Branch_that_does_not_issue_keeps_the_text()
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedRemarksScenarioAsync(load, contract);
        (await _db.Context.Branchs.SingleAsync()).IssuesNfe = false;
        await _db.SaveChangesAsync();
        var invoice = WithDelivery(InvoiceFor(load, contract, release, 40_000m), "texto do operador");

        await Service("STANDALONE", remarksErp: "STANDALONE").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("texto do operador", saved.TaxPayerComments);
    }

    private async Task<(ShipmentLoad Load, SalesContract Contract, SalesShipmentRelease Release,
        StorageTransaction Shipment)> SeedAsync()
    {
        var load = new ShipmentLoad
        {
            Key = Guid.NewGuid(),
            Code = "CG000007",
            BranchCode = "01",
            ItemCode = "SOJA",
            ItemName = "SOJA EM GRAOS",
            UnitOfMeasureCode = "KG",
            TruckCode = "ABC1D23",
            // O guard de faturamento exige transportadora na carga e igual à do documento.
            CarrierCardCode = Carrier,
            CarrierName = "TRANSPORTES YOKOTOBI LTDA",
            TotalQuantity = 90_000m,
            Status = ShipmentLoadStatus.Open,
        };

        var contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 1_000_000m);
        var release = SalesContractsAllocationTestSupport.NewRelease(contract.Key, released: 1_000_000m);

        var shipment = new StorageTransaction
        {
            Key = Guid.NewGuid(),
            Code = "R1",
            CardCode = CardCode,
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            WarehouseCode = "ARM01",
            BranchCode = "01",
            TruckCode = "ABC1D23",
            GrossWeight = 90_000m,
            NetWeight = 90_000m,
            TransactionType = StorageTransactionType.SalesShipment,
            TransactionStatus = StorageTransactionsStatus.Confirmed,
            ShipmentLoadKey = load.Key,
        };

        _db.Context.ShipmentLoads.Add(load);
        _db.Context.SalesContracts.Add(contract);
        _db.Context.SalesShipmentReleases.Add(release);
        _db.Context.StorageTransactions.Add(shipment);
        _db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", StateCode = "RS" });
        await _db.SaveChangesAsync();

        return (load, contract, release, shipment);
    }

    private static SalesInvoice InvoiceFor(
        ShipmentLoad load, SalesContract contract, SalesShipmentRelease release, decimal quantity)
    {
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(),
            CardCode = CardCode,
            BranchCode = "01",
            ShipmentLoadKey = load.Key,
            TruckingCompanyCode = Carrier,
            InvoiceStatus = InvoiceStatus.Pending,
            InvoiceType = SalesInvoiceType.Normal,
        };

        invoice.AddItem(new SalesInvoiceItem
        {
            Key = Guid.NewGuid(),
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            Quantity = quantity,
            UnitPrice = 90m,
            SalesContractKey = contract.Key,
            SalesShipmentReleaseKey = release.Key,
        });

        return invoice;
    }

    private async Task SeedProductLedgerAsync(string? ledger)
    {
        _db.Context.LedgerAccounts.Add(new LedgerAccount { Code = "3.1.01", Name = "Receita de vendas", AllowsPosting = true });
        _db.Context.Items.Add(new Item { ItemCode = "SOJA", ItemName = "SOJA EM GRAOS", LedgerAccountCode = ledger });
        await _db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("STANDALONE", "3.1.01", "3.1.01")]
    [InlineData("STANDALONE", null, null)]
    [InlineData("SAPB1", "3.1.01", null)]
    public async Task Billing_the_load_brings_the_product_ledger_account_to_the_line(
        string erp, string? productLedger, string? expected)
    {
        var (load, contract, release, _) = await SeedAsync();
        await SeedProductLedgerAsync(productLedger);
        var invoice = InvoiceFor(load, contract, release, 40_000m);

        await Service(accountingErp: erp).ExecuteAsync(invoice, "tester");

        var line = await _db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync();
        Assert.Equal(expected, line.LedgerAccountCode);
    }

    [Fact]
    public async Task Billing_the_load_creates_the_firm_receivable()
    {
        var (load, contract, release, _) = await SeedAsync();
        var usage = await new UsageService(_db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = "Venda", Direction = UsageDirection.Outgoing, CfopOutgoingInState = "5102", CfopOutgoingOutState = "6102",
            CreatesFinancialDocument = true,
        });
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.Items.Single().UsageCode = usage.Code;

        await Service(salesFirmSync: FinancialDocumentTestServices.SalesFirmSync(_db)).ExecuteAsync(invoice, "tester");

        var firm = await _db.Context.FinancialDocuments.AsNoTracking().SingleAsync();
        Assert.Equal(FinancialDocumentNature.Firm, firm.Nature);
        Assert.Equal(3_600_000m, firm.NetAmount);
        Assert.Equal(contract.Key, firm.SalesContractKey);
        Assert.Equal(invoice.Key, firm.SalesInvoiceKey);
    }

    [Fact]
    public async Task Billing_part_of_the_load_leaves_it_partially_invoiced_with_balance()
    {
        var (load, contract, release, _) = await SeedAsync();

        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester");

        var saved = await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, saved.Status);
        Assert.Equal(40_000m, saved.InvoicedQuantity);
        Assert.Equal(50_000m, saved.AvailableQuantity);

        // O ledger do contrato e o eixo da liberação acompanham.
        var allocation = Assert.Single(await _db.Context.SalesContractsAllocations.AsNoTracking().ToListAsync());
        Assert.Equal(SalesContractAllocationOrigin.Billing, allocation.Origin);
        Assert.Equal(40_000m, allocation.Volume);

        var savedRelease = await _db.Context.SalesShipmentReleases.AsNoTracking().SingleAsync();
        Assert.Equal(40_000m, savedRelease.ShippedQuantity);
    }

    [Fact]
    public async Task The_load_invoice_never_writes_shipment_links()
    {
        var (load, contract, release, shipment) = await SeedAsync();

        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester");

        var savedShipment = await _db.Context.StorageTransactions.AsNoTracking().SingleAsync();
        // Com N notas por carga, SalesInvoiceKey não tem dono único — preenchê-lo com "uma
        // das notas" é mentira estrutural que o guard de duplicidade leria como "já faturado".
        Assert.Null(savedShipment.SalesInvoiceKey);
        Assert.Null(savedShipment.SalesShipmentReleaseKey);
        Assert.Equal(shipment.Key, savedShipment.Key);

        var savedInvoice = await _db.Context.SalesInvoices
            .AsNoTracking().Include(x => x.SalesTransactions).SingleAsync();
        Assert.Empty(savedInvoice.SalesTransactions);
        Assert.Equal(load.Key, savedInvoice.ShipmentLoadKey);
        Assert.Equal(InvoiceStatus.Confirmed, savedInvoice.InvoiceStatus);
    }

    /// <summary>
    /// Spec 2026-10-06 §8: o faturamento da carga grava o tipo escolhido no diálogo — o "Outro" (talão, nota de papel)
    /// não pode virar NF-e no caminho e cair na fila de transmissão.
    /// </summary>
    [Fact]
    public async Task Billing_keeps_the_tax_document_kind_chosen_in_the_payload()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.TaxDocumentKind = TaxDocumentKind.Other;

        await Service().ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(TaxDocumentKind.Other, saved.TaxDocumentKind);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
    }

    /// <summary>
    /// A action devolve a chave e o número do documento criado: o detalhe da carga leva o usuário direto a ele.
    /// </summary>
    [Fact]
    public async Task The_billing_action_returns_the_created_document_key_and_number()
    {
        var (load, contract, release, _) = await SeedAsync();
        var controller = new SiagroB1.Web.Actions.ShipmentBilling.ShipmentBillingCreateSalesInvoiceController(Service())
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            },
        };

        var result = await controller.PostAsync(new Microsoft.AspNetCore.OData.Formatter.ODataActionParameters
        {
            ["SalesInvoice"] = InvoiceFor(load, contract, release, 40_000m),
        });

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result);
        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        var body = ok.Value!;
        Assert.Equal(saved.Key, body.GetType().GetProperty("key")!.GetValue(body));
        Assert.Equal(saved.InvoiceNumber, body.GetType().GetProperty("invoiceNumber")!.GetValue(body));
    }

    [Fact]
    public async Task Billing_the_rest_closes_the_load_and_the_shipments()
    {
        var (load, contract, release, shipment) = await SeedAsync();

        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester");
        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 50_000m), "tester");

        var saved = await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadStatus.Invoiced, saved.Status);
        Assert.Equal(decimal.Zero, saved.AvailableQuantity);

        var savedShipment = await _db.Context.StorageTransactions
            .AsNoTracking().SingleAsync(x => x.Key == shipment.Key);
        Assert.Equal(StorageTransactionsStatus.Invoiced, savedShipment.TransactionStatus);
    }

    [Fact]
    public async Task Billing_beyond_the_balance_is_refused_without_writing_anything()
    {
        var (load, contract, release, _) = await SeedAsync();

        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 90_000m), "tester");

        await Assert.ThrowsAsync<ApplicationException>(
            () => Service().ExecuteAsync(InvoiceFor(load, contract, release, 1_000m), "tester"));

        // Uma tentativa recusada não pode deixar rastro: o guard roda antes de qualquer escrita.
        Assert.Equal(1, await _db.Context.SalesInvoices.CountAsync());
        Assert.Equal(90_000m, (await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).InvoicedQuantity);
    }

    /// <summary>
    /// Spec 2026-10-07 §4.2: na filial que emite NF-e, contrato sem complemento fiscal recusa o faturamento da carga
    /// antes de qualquer gravação — nenhum documento, nenhum consumo da carga.
    /// </summary>
    [Fact]
    public async Task Shipment_billing_without_complement_creates_no_document()
    {
        var (load, contract, release, _) = await SeedAsync();
        (await _db.Context.Branchs.SingleAsync()).IssuesNfe = true;
        await _db.SaveChangesAsync();

        var e = await Assert.ThrowsAnyAsync<Exception>(
            () => Service("STANDALONE").ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester"));

        Assert.Contains($"O contrato {contract.Code} não tem complemento fiscal", e.Message);
        Assert.Equal(0, await _db.Context.SalesInvoices.CountAsync());
        Assert.Equal(0m, (await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).InvoicedQuantity);
    }

    [Fact]
    public async Task Billing_records_a_Billed_movement_with_the_balance_after()
    {
        var (load, contract, release, _) = await SeedAsync();

        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester");

        var movement = await _db.Context.ShipmentLoadMovements.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadMovementType.Billed, movement.MovementType);
        // Quantidade ASSINADA: consumo é negativo.
        Assert.Equal(-40_000m, movement.Quantity);
        Assert.Equal(50_000m, movement.BalanceAfter);
        Assert.NotNull(movement.SalesInvoiceKey);
    }

    [Fact]
    public async Task A_cancelled_load_cannot_be_billed()
    {
        var (load, contract, release, _) = await SeedAsync();

        var tracked = await _db.Context.ShipmentLoads.SingleAsync();
        tracked.Status = ShipmentLoadStatus.Cancelled;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<ApplicationException>(
            () => Service().ExecuteAsync(InvoiceFor(load, contract, release, 1_000m), "tester"));

        Assert.Equal(0, await _db.Context.SalesInvoices.CountAsync());
    }

    [Fact]
    public async Task A_contract_with_no_balance_is_still_billed()
    {
        // O faturamento NÃO valida saldo de contrato — decisão preservada de propósito
        // (ver o <remarks> de ShipmentBillingCreateSalesInvoiceService). O caminhão já saiu.
        var (load, contract, release, _) = await SeedAsync();

        var trackedContract = await _db.Context.SalesContracts.SingleAsync();
        trackedContract.TotalVolume = 10_000m;
        trackedContract.AllocatedVolume = 10_000m;
        await _db.SaveChangesAsync();

        await Service().ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester");

        var saved = await _db.Context.SalesContracts.AsNoTracking().SingleAsync();
        Assert.True(saved.AvaiableVolume < decimal.Zero);
        Assert.Equal(1, await _db.Context.SalesInvoices.CountAsync());
    }

    /// <summary>O faturamento grava Confirmado direto: respeita a trava do mês fechado do estoque fiscal.</summary>
    [Fact]
    public async Task Billing_into_a_closed_fiscal_stock_month_is_refused_without_writing_anything()
    {
        var (load, contract, release, _) = await SeedAsync();
        _db.Context.FiscalStockPeriods.Add(new FiscalStockPeriod
            { BranchCode = "01", Year = 2026, Month = 9, Status = FiscalStockPeriodStatus.Closed });
        await _db.SaveChangesAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.InvoiceDate = new DateTime(2026, 9, 30);
        invoice.Items.Single().MovesFiscalInventory = true;

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Service().ExecuteAsync(invoice, "tester"));

        Assert.Equal(
            "O estoque fiscal de 09/2026 da filial 01 está fechado. Use uma data de entrada no estoque a partir de 01/10/2026 ou peça a reabertura do mês.",
            e.Message);
        // A trava roda depois do create (o cálculo de impostos é que marca MovesFiscalInventory), dentro da transação:
        // no SQL Server o rollback desfaz o documento; o InMemory não tem transação, então confere-se o resto.
        Assert.Empty(await _db.Context.SalesContractsAllocations.AsNoTracking().ToListAsync());
        Assert.Equal(0m, (await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).InvoicedQuantity);
    }

    private static SapInvoiceLink Link(string? cfop = "5102") =>
        new(DocEntry: 4321, DocNum: 987, TaxDocumentNumber: "1234", TaxDocumentSeries: "1",
            AccessKey: "35261112345678000199550010000012341000012349", Cfop: cfop);

    [Fact]
    public async Task Sapb1_manual_billing_without_link_keeps_the_nfe_document_without_number()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.TaxDocumentKind = TaxDocumentKind.Nfe;
        invoice.WithoutTaxDocument = false;

        await Service(erpMode: "SAPB1").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(TaxDocumentKind.Nfe, saved.TaxDocumentKind);
        Assert.False(saved.WithoutTaxDocument);
        Assert.Null(saved.TaxDocumentNumber);
        Assert.Null(saved.TaxDocumentSeries);
        Assert.Null(saved.ChaveNFe);
        Assert.Null(saved.SapDocEntry);
    }

    [Fact]
    public async Task Sapb1_billing_with_kind_other_marks_without_tax_document_even_if_flag_not_sent()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.TaxDocumentKind = TaxDocumentKind.Other;

        await Service(erpMode: "SAPB1").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(TaxDocumentKind.Other, saved.TaxDocumentKind);
        Assert.True(saved.WithoutTaxDocument);
    }

    [Fact]
    public async Task Billing_in_sapb1_keeps_document_kind_sent_by_the_client()
    {
        // Tela antiga em cache ainda manda "Sem NF": o serviço não corrige mais.
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.TaxDocumentKind = TaxDocumentKind.Other;
        invoice.WithoutTaxDocument = true;

        await Service(erpMode: "SAPB1").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(TaxDocumentKind.Other, saved.TaxDocumentKind);
        Assert.True(saved.WithoutTaxDocument);
    }

    [Theory]
    [InlineData(false, TaxDocumentKind.Nfe)]
    [InlineData(true, TaxDocumentKind.Other)]
    public async Task Sapb1_billing_with_link_stores_the_sap_document_and_the_usual_effects(
        bool withoutTaxDocument, TaxDocumentKind payloadKind)
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.TaxDocumentKind = payloadKind;
        invoice.WithoutTaxDocument = withoutTaxDocument;

        await Service(erpMode: "SAPB1").ExecuteAsync(invoice, "tester", Link());

        var saved = await _db.Context.SalesInvoices.AsNoTracking().Include(x => x.Items).SingleAsync();
        Assert.Equal(TaxDocumentKind.Nfe, saved.TaxDocumentKind);
        Assert.False(saved.WithoutTaxDocument);
        Assert.Equal(4321, saved.SapDocEntry);
        Assert.Equal(987, saved.SapDocNum);
        Assert.Equal("1234", saved.TaxDocumentNumber);
        Assert.Equal("1", saved.TaxDocumentSeries);
        Assert.Equal("35261112345678000199550010000012341000012349", saved.ChaveNFe);
        Assert.Equal("5102", Assert.Single(saved.Items).Cfop);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);

        var allocation = Assert.Single(await _db.Context.SalesContractsAllocations.AsNoTracking().ToListAsync());
        Assert.Equal(40_000m, allocation.Volume);
        var savedLoad = await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync();
        Assert.Equal(40_000m, savedLoad.InvoicedQuantity);
        Assert.Equal(ShipmentLoadStatus.PartiallyInvoiced, savedLoad.Status);
        var movement = await _db.Context.ShipmentLoadMovements.AsNoTracking().SingleAsync();
        Assert.Equal(ShipmentLoadMovementType.Billed, movement.MovementType);
    }

    [Fact]
    public async Task Sapb1_billing_with_link_accepts_a_null_access_key()
    {
        var (load, contract, release, _) = await SeedAsync();

        await Service(erpMode: "SAPB1").ExecuteAsync(
            InvoiceFor(load, contract, release, 40_000m), "tester", Link() with { AccessKey = null });

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Null(saved.ChaveNFe);
        Assert.Equal(4321, saved.SapDocEntry);
    }

    [Fact]
    public async Task Standalone_billing_without_link_keeps_the_nfe_payload()
    {
        var (load, contract, release, _) = await SeedAsync();
        var invoice = InvoiceFor(load, contract, release, 40_000m);
        invoice.TaxDocumentKind = TaxDocumentKind.Nfe;

        await Service("STANDALONE", erpMode: "STANDALONE").ExecuteAsync(invoice, "tester");

        var saved = await _db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(TaxDocumentKind.Nfe, saved.TaxDocumentKind);
        Assert.False(saved.WithoutTaxDocument);
    }

    [Fact]
    public async Task Standalone_billing_with_link_is_refused_and_persists_nothing()
    {
        var (load, contract, release, _) = await SeedAsync();

        var e = await Assert.ThrowsAnyAsync<Exception>(() => Service("STANDALONE", erpMode: "STANDALONE")
            .ExecuteAsync(InvoiceFor(load, contract, release, 40_000m), "tester", Link()));

        Assert.Contains("Vínculo com nota fiscal do SAP disponível somente com integração SAP Business One.", e.Message);
        Assert.Empty(await _db.Context.SalesInvoices.AsNoTracking().ToListAsync());
        Assert.Empty(await _db.Context.SalesContractsAllocations.AsNoTracking().ToListAsync());
        Assert.Equal(0m, (await _db.Context.ShipmentLoads.AsNoTracking().SingleAsync()).InvoicedQuantity);
    }
}
