using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.SalesContracts;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Com a regra ativa, o documento Normal confirma pelo Confirmar e transmite a NF-e depois (spec 2026-10-06 D1); a
/// devolução própria também (GAC-1226, spec 2026-11-30 §6.3), salvo com a NF-e em processamento, denegada ou
/// cancelada. SAPB1 e STANDALONE sem a chave confirmam como sempre.
/// </summary>
public class SalesInvoicesConfirmNfeGuardTests
{
    private static SalesInvoicesConfirmService Confirm(UnitOfWork db, string erp)
    {
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);

        return new SalesInvoicesConfirmService(db,
            new SalesShipmentReleasesRecalculateShippedService(db.Context),
            new SalesContractsAllocationCreateService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesContractsAllocationCreateForReturnService(db, new SalesContractsFixedVolumeService(db.Context)),
            new SalesInvoicesUsageGuardService(usages),
            new SalesContractsAllocationCreateForFiscalAdjustmentService(db, new SalesContractsFixedVolumeService(db.Context)),
            new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            new FakeStringLocalizer<Resource>(),
            TaxTestServices.Gate(db, erp));
    }

    [Fact]
    public async Task Custody_guard_runs_after_the_pending_check()
    {
        var db = TestDb.CreateUnitOfWork();
        var seed = await StorageCustodySeed.CreateAsync(db);
        var t = await seed.AddTransactionAsync();
        // Já cancelada e sem a entrada: a guarda reclamaria da cadeia, mas o que importa é o status.
        var invoice = await seed.AddSalesDocumentAsync(t, StorageCustodyRole.ProcessingSymbolicReturn, 30_000m, InvoiceStatus.Cancelled);

        var e = await Assert.ThrowsAsync<ApplicationException>(() => Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal("Invoice is not pending.", e.Message);
    }

    /// <summary>Documento AVULSO de uma linha, natureza sem efeito no contrato, filial com a chave.</summary>
    private static async Task<(UnitOfWork Db, SalesInvoice Invoice)> SeedAsync(
        bool issuesNfe = true, NfeStatus nfe = NfeStatus.None, SalesInvoiceType type = SalesInvoiceType.Normal,
        bool nfeReturn = false)
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "CEAGUI", StateCode = "SP", TaxRegime = TaxRegime.Normal, IssuesNfe = issuesNfe });
        await db.SaveChangesAsync();

        var usage = await new UsageService(db, NullLogger<UsageService>.Instance).CreateAsync(new UsageModel
        {
            Name = "Venda", CfopOutgoingInState = "5102", CfopOutgoingOutState = "6102", RequiresQuantity = false,
        });

        var contract = SalesContractsAllocationTestSupport.NewContract(totalVolume: 1_000m);

        // Devolução: precisa de uma origem confirmada com a linha que ela devolve.
        var origin = SalesContractsAllocationTestSupport.NewInvoice(InvoiceStatus.Confirmed);
        origin.BranchCode = "01";
        var originItem = SalesContractsAllocationTestSupport.NewItem(origin, contract.Key, releaseKey: null, 100m);
        originItem.UsageCode = usage.Code;

        var invoice = SalesContractsAllocationTestSupport.NewInvoice(
            InvoiceStatus.Pending, type, originKey: type == SalesInvoiceType.Return ? origin.Key : null);
        invoice.BranchCode = "01";
        invoice.NfeStatus = nfe;
        invoice.IsNfeReturn = nfeReturn;
        invoice.NetWeight = invoice.GrossWeight = 100m; // devolução: o peso do cabeçalho fecha com a linha
        SalesContractsAllocationTestSupport.NewItem(
            invoice, contract.Key, releaseKey: null, 100m,
            originItemKey: type == SalesInvoiceType.Return ? originItem.Key : null).UsageCode = usage.Code;

        db.Context.SalesContracts.Add(contract);
        if (type == SalesInvoiceType.Return)
            db.Context.SalesInvoices.Add(origin);
        db.Context.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();

        return (db, invoice);
    }

    private static async Task<InvoiceStatus?> StatusAsync(UnitOfWork db, Guid key) =>
        (await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == key)).InvoiceStatus;

    [Fact]
    public async Task Rule_active_confirms_a_normal_document_directly()
    {
        var (db, invoice) = await SeedAsync();

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    [Fact]
    public async Task Rule_active_confirms_a_document_of_kind_other()
    {
        var (db, invoice) = await SeedAsync();
        invoice.TaxDocumentKind = TaxDocumentKind.Other;
        await db.SaveChangesAsync();

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    /// <summary>Devolução não-própria confirma diretamente: a guarda só vale para a devolução própria (IsNfeReturn=true).</summary>
    [Fact]
    public async Task Rule_active_still_confirms_a_return_directly()
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return);

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    [Fact]
    public async Task Rule_active_confirms_with_authorized_nfe()
    {
        var (db, invoice) = await SeedAsync(nfe: NfeStatus.Authorized);

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    [Fact]
    public async Task Sapb1_with_the_flag_in_the_database_confirms_as_today()
    {
        var (db, invoice) = await SeedAsync();

        await Confirm(db, "SAPB1").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    [Fact]
    public async Task Standalone_without_the_flag_confirms_as_today()
    {
        var (db, invoice) = await SeedAsync(issuesNfe: false);

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    /// <summary>GAC-1226 fatia 3: a devolução própria confirma primeiro e a NF-e vem depois (spec 2026-11-30 §6.3).</summary>
    [Theory]
    [InlineData(NfeStatus.None)]
    [InlineData(NfeStatus.Rejected)]
    public async Task Rule_active_confirms_an_own_return_before_its_nfe(NfeStatus nfe)
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true, nfe: nfe);

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    /// <summary>Com a NF-e na SEFAZ, é o retorno dela que confirma: confirmar à mão no meio confirmaria duas vezes.</summary>
    [Fact]
    public async Task Own_return_with_the_nfe_in_processing_is_not_confirmed()
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true, nfe: NfeStatus.Processing);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal("A NF-e deste documento está em processamento na SEFAZ: aguarde e use Consultar situação.", ex.Message);
        Assert.Equal(InvoiceStatus.Pending, await StatusAsync(db, invoice.Key));
    }

    /// <summary>NF-e denegada ou cancelada não sai mais: confirmar devolveria saldo por uma nota morta.</summary>
    [Theory]
    [InlineData(NfeStatus.Denied)]
    [InlineData(NfeStatus.Cancelled)]
    public async Task Own_return_with_a_dead_nfe_is_not_confirmed(NfeStatus nfe)
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true, nfe: nfe);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal("A NF-e deste documento foi denegada ou cancelada: cancele o documento.", ex.Message);
        Assert.Equal(InvoiceStatus.Pending, await StatusAsync(db, invoice.Key));
    }

    [Fact]
    public async Task Own_return_with_authorized_nfe_is_confirmed()
    {
        var (db, invoice) = await SeedAsync(type: SalesInvoiceType.Return, nfeReturn: true, nfe: NfeStatus.Authorized);

        await Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    /// <summary>Linha legada: NF-e denegada ou cancelada não sai mais — confirmar baixaria o contrato por uma nota morta.</summary>
    [Theory]
    [InlineData(NfeStatus.Denied)]
    [InlineData(NfeStatus.Cancelled)]
    public async Task Rule_active_refuses_confirming_a_normal_document_with_a_dead_nfe(NfeStatus nfe)
    {
        var (db, invoice) = await SeedAsync(nfe: nfe);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => Confirm(db, "STANDALONE").ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal("A NF-e deste documento foi denegada ou cancelada: cancele o documento.", ex.Message);
        Assert.Equal(InvoiceStatus.Pending, await StatusAsync(db, invoice.Key));
    }

    [Theory]
    [InlineData(NfeStatus.Denied)]
    [InlineData(NfeStatus.Cancelled)]
    public async Task Sapb1_confirms_regardless_of_the_nfe_status(NfeStatus nfe)
    {
        var (db, invoice) = await SeedAsync(nfe: nfe);

        await Confirm(db, "SAPB1").ExecuteAsync(invoice.Key, "tester");

        Assert.Equal(InvoiceStatus.Confirmed, await StatusAsync(db, invoice.Key));
    }

    [Fact]
    public async Task Confirm_refuses_sales_custody_document_with_changed_quantity()
    {
        var db = TestDb.CreateUnitOfWork();
        var seed = await StorageCustodySeed.CreateAsync(db);
        var t = await seed.AddTransactionAsync(StorageTransactionType.Shipment, net: 15_000m);
        var doc = await seed.AddSalesDocumentAsync(t, StorageCustodyRole.StorageReturn, 14_000m);

        var e = await Assert.ThrowsAsync<DefaultException>(() => Confirm(db, "STANDALONE").ExecuteAsync(doc.Key, "tester"));

        Assert.Contains("precisa ter a quantidade do romaneio", e.Message);
    }
}
