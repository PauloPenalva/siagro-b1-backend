using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services.PurchaseContracts;
using SiagroB1.Application.Services.ShipmentReleases;
using SiagroB1.Application.Services.ShippingTransactions;
using SiagroB1.Application.Services.StorageAddresses;
using SiagroB1.Application.Services.StorageTransactions;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Commons.Resources;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.ShippingTransactions;

/// <summary>
/// GAC-1237: as duas pernas de uma Expedição de Grãos (compra 8 + saída 7) só se desfazem JUNTAS,
/// pelo Estornar Embarque. O Cancelar/Estornar genérico da tela de Romaneios aceitava a saída
/// sozinha (origem StorageTransaction, sem carga, sem alocação) e deixava a compra confirmada e
/// alocada — presa, porque a alocação da perna de compra não se remove pela tela e o estorno
/// genérico recusa romaneio alocado.
/// </summary>
public class ShippingLegGenericCancelGuardTests
{
    private readonly UnitOfWork _db = TestDb.CreateUnitOfWork();

    private ShipmentReleasesRecalculateShippedService Recalc() => new(_db.Context);

    private StorageTransactionsGetService GetService() =>
        new(_db, NullLogger<StorageTransactionsGetService>.Instance);

    private ShippingTransactionsCreateService CreateService()
    {
        var recalc = Recalc();
        var guard = new ShipmentReleaseMovementGuardService(_db.Context);
        var docNumbers = new FakeDocNumberSequenceService();

        var storageCreate = new StorageTransactionsCreateService(
            _db,
            docNumbers,
            new FakeBusinessPartnerService(new() { ["F0001"] = "Fornecedor" }),
            new FakeItemService(new() { ["SOJA"] = "SOJA EM GRAOS" }),
            new FakeWarehouseService(new() { ["01"] = "Armazém 01" }),
            recalc,
            guard,
            NullLogger<StorageTransactionsCreateService>.Instance);

        var storageConfirmed = new StorageTransactionsConfirmedService(
            _db,
            new FakeStringLocalizer<Resource>(),
            recalc,
            guard,
            NullLogger<StorageTransactionsConfirmedService>.Instance);

        var storageCopy = new StorageTransactionsCopyService(_db, docNumbers, storageCreate, new FakeStringLocalizer<Resource>());

        var allocationCreate = new PurchaseContractsAllocationCreateService(_db, GetService());

        return new ShippingTransactionsCreateService(
            _db, storageCreate, storageConfirmed, storageCopy, allocationCreate, recalc,
            new FakeStorageAddressBalanceReader(100_000m));
    }

    private StorageTransactionsCancelService GenericCancel() => new(_db, Recalc());

    private StorageTransactionsReverseService GenericReverse() =>
        new(_db, new StorageAddressesGetBalanceService(null!), Recalc(), new FakeStringLocalizer<Resource>());

    private ShippingTransactionsReverseService ShippingReverse() =>
        new(_db,
            GetService(),
            new PurchaseContractsAllocationDeleteService(
                _db, NullLogger<PurchaseContractsAllocationDeleteService>.Instance),
            Recalc(),
            NullLogger<ShippingTransactionsReverseService>.Instance);

    private async Task<(PurchaseContract Contract, ShipmentRelease Release, ShippingTransaction Shipping)> SeedPairAsync()
    {
        var contract = new PurchaseContract
        {
            Key = Guid.NewGuid(),
            Code = "PC-001",
            CardCode = "F0001",
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            HarvestSeasonCode = "2026",
            DeliveryLocationCode = "01",
            Status = ContractStatus.Approved,
            TotalVolume = 10000m,
            AllocatedVolume = 0m,
        };

        var release = new ShipmentRelease
        {
            Key = Guid.NewGuid(),
            PurchaseContractKey = contract.Key,
            DeliveryLocationCode = "01",
            ReleasedQuantity = 1500m,
            ShippedQuantity = 0m,
            Status = ReleaseStatus.Actived,
        };

        _db.Context.PurchaseContracts.Add(contract);
        _db.Context.ShipmentReleases.Add(release);
        await _db.Context.SaveChangesAsync();

        var purchase = new StorageTransaction
        {
            Key = Guid.NewGuid(),
            CardCode = "F0001",
            ItemCode = "SOJA",
            UnitOfMeasureCode = "KG",
            WarehouseCode = "01",
            TransactionType = StorageTransactionType.Purchase,
            TransactionStatus = StorageTransactionsStatus.Pending,
            GrossWeight = 1000m,
            ShipmentReleaseKey = release.Key,
        };

        var shipping = await CreateService().ExecuteAsync(contract.Key, purchase, "tester");
        return (contract, release, shipping);
    }

    private async Task AssertPairUntouchedAsync(ShipmentRelease release, ShippingTransaction shipping)
    {
        var legs = await _db.Context.StorageTransactions.AsNoTracking()
            .Where(x => x.Key == shipping.PurchaseStorageTransactionKey || x.Key == shipping.SalesStorageTransactionKey)
            .ToListAsync();
        Assert.Equal(2, legs.Count);
        Assert.All(legs, x => Assert.Equal(StorageTransactionsStatus.Confirmed, x.TransactionStatus));

        var reloaded = await _db.Context.ShipmentReleases.AsNoTracking().SingleAsync(x => x.Key == release.Key);
        Assert.Equal(1000m, reloaded.ShippedQuantity);
    }

    [Fact]
    public async Task Cancel_RecusaAPernaDeSaidaDaExpedicao()
    {
        var (_, release, shipping) = await SeedPairAsync();

        var error = await Assert.ThrowsAsync<ApplicationException>(
            () => GenericCancel().ExecuteAsync(shipping.SalesStorageTransactionKey, "tester"));

        Assert.Contains("Estornar Embarque", error.Message);
        await AssertPairUntouchedAsync(release, shipping);
    }

    [Fact]
    public async Task Cancel_RecusaAPernaDeCompraDaExpedicao()
    {
        var (_, release, shipping) = await SeedPairAsync();

        var error = await Assert.ThrowsAsync<ApplicationException>(
            () => GenericCancel().ExecuteAsync(shipping.PurchaseStorageTransactionKey!.Value, "tester"));

        Assert.Contains("Estornar Embarque", error.Message);
        await AssertPairUntouchedAsync(release, shipping);
    }

    [Fact]
    public async Task Reverse_RecusaAPernaDeSaidaDaExpedicao()
    {
        var (_, release, shipping) = await SeedPairAsync();

        var error = await Assert.ThrowsAsync<ApplicationException>(
            () => GenericReverse().ExecuteAsync(shipping.SalesStorageTransactionKey, "tester"));

        Assert.Contains("Estornar Embarque", error.Message);
        await AssertPairUntouchedAsync(release, shipping);
    }

    /// <summary>
    /// Antes a recusa vinha da alocação ("remove them before reversing"), que manda o usuário
    /// para um beco: a alocação da perna de compra não se remove pela tela.
    /// </summary>
    [Fact]
    public async Task Reverse_RecusaAPernaDeCompraDaExpedicao_ApontandoOEstornoDoEmbarque()
    {
        var (_, release, shipping) = await SeedPairAsync();

        var error = await Assert.ThrowsAsync<ApplicationException>(
            () => GenericReverse().ExecuteAsync(shipping.PurchaseStorageTransactionKey!.Value, "tester"));

        Assert.Contains("Estornar Embarque", error.Message);
        await AssertPairUntouchedAsync(release, shipping);
    }

    /// <summary>
    /// Conserto do par que JÁ ficou pela metade em produção (romaneios 00021524/00021525): com a
    /// saída cancelada pelo caminho genérico, o Estornar Embarque ainda termina o serviço —
    /// cancela a compra, devolve a alocação ao contrato e o saldo à liberação.
    /// </summary>
    [Fact]
    public async Task EstornarEmbarque_ComASaidaJaCanceladaSozinha_TerminaDeDesfazerOPar()
    {
        var (contract, release, shipping) = await SeedPairAsync();
        var purchaseKey = shipping.PurchaseStorageTransactionKey!.Value;
        var salesKey = shipping.SalesStorageTransactionKey;

        var sales = await _db.Context.StorageTransactions.SingleAsync(x => x.Key == salesKey);
        sales.TransactionStatus = StorageTransactionsStatus.Cancelled;
        await _db.Context.SaveChangesAsync();

        await ShippingReverse().ExecuteAsync(salesKey, "tester");

        var purchase = await _db.Context.StorageTransactions.AsNoTracking().SingleAsync(x => x.Key == purchaseKey);
        Assert.Equal(StorageTransactionsStatus.Cancelled, purchase.TransactionStatus);
        Assert.False(await _db.Context.PurchaseContractsAllocations.AsNoTracking()
            .AnyAsync(x => x.StorageTransactionKey == purchaseKey));
        Assert.False(await _db.Context.ShippingTransactions.AsNoTracking().AnyAsync());

        var reloadedContract = await _db.Context.PurchaseContracts.AsNoTracking().SingleAsync(x => x.Key == contract.Key);
        Assert.Equal(0m, reloadedContract.AllocatedVolume);
        var reloadedRelease = await _db.Context.ShipmentReleases.AsNoTracking().SingleAsync(x => x.Key == release.Key);
        Assert.Equal(0m, reloadedRelease.ShippedQuantity);
    }

    /// <summary>Romaneio já estornado não tem mais Expedição: a resposta diz isso, em português.</summary>
    [Fact]
    public async Task EstornarEmbarque_SemExpedicaoViva_DizQueJaFoiEstornado()
    {
        var (_, _, shipping) = await SeedPairAsync();
        var salesKey = shipping.SalesStorageTransactionKey;
        await ShippingReverse().ExecuteAsync(salesKey, "tester");

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => ShippingReverse().ExecuteAsync(salesKey, "tester"));

        Assert.Contains("já foi estornado", error.Message);
    }
}
