using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>
/// Acrescenta às observações do documento de saída os dados da carga (local de entrega, motorista, placa do
/// reboque e local de carregamento), nos dois modos. Só entra no documento de CARGA, Normal, tipo NF-e, de filial
/// em que o Siagro emite NF-e (<see cref="NfeIssuanceGate"/>): quem não entra no fluxo mantém o texto como está.
/// </summary>
/// <remarks>
/// Roda ANTES da criação do documento: o texto do contrato é posto na frente dentro de
/// <c>SalesInvoicesCreateService</c>, o que deixa a ordem final "contrato | operador | bloco". Em SAPB1 o
/// "armazém" do Siagro é um parceiro, não o depósito do SAP — por isso vem de <see cref="IWarehouseService"/>.
/// </remarks>
public class SalesInvoiceLoadRemarksService(
    IUnitOfWork db, NfeIssuanceGate gate, IBusinessPartnerService partners, IWarehouseService warehouses)
{
    public async Task ApplyAsync(SalesInvoice invoice)
    {
        if (invoice.ShipmentLoadKey is not { } loadKey
            || invoice.InvoiceType != SalesInvoiceType.Normal
            || invoice.IsNfeReturn
            || invoice.TaxDocumentKind != TaxDocumentKind.Nfe
            || !await gate.IsActiveAsync(invoice.BranchCode))
            return;

        var load = await db.Context.ShipmentLoads.AsNoTracking().FirstOrDefaultAsync(x => x.Key == loadKey);
        if (load is null) return;

        var block = SalesInvoiceLoadRemarks.Compose(await BuildAsync(invoice, load));
        if (block is null) return;

        invoice.TaxPayerComments = SalesInvoiceLoadRemarks.Append(invoice.TaxPayerComments, block);
    }

    private async Task<LoadRemarksData> BuildAsync(SalesInvoice invoice, ShipmentLoad load)
    {
        string? deliveryName = null, deliveryTaxId = null, deliveryAddress = null;

        if (!string.IsNullOrWhiteSpace(invoice.DeliveryCardCode))
        {
            var partner = await partners.GetByIdAsync(invoice.DeliveryCardCode);
            deliveryName = partner?.CardName ?? invoice.DeliveryCardName;
            deliveryTaxId = partner?.TaxId;
            deliveryAddress = partner is null ? null : FormatAddress(partner.Addresses);
        }

        TruckDriver? driver = null;
        if (!string.IsNullOrWhiteSpace(load.TruckDriverCode))
            driver = await db.Context.TruckDrivers.AsNoTracking().FirstOrDefaultAsync(x => x.Code == load.TruckDriverCode);

        string? loadingPlace = null;
        if (!string.IsNullOrWhiteSpace(load.WarehouseCode))
        {
            var warehouse = await warehouses.GetByIdAsync(load.WarehouseCode);
            loadingPlace = warehouse is null
                ? load.WarehouseName
                : JoinPlace(warehouse.Name, warehouse.City, warehouse.State);
        }

        return new LoadRemarksData(
            deliveryName, deliveryTaxId, deliveryAddress,
            driver?.Name ?? load.TruckDriverName, driver?.Document, driver?.LicenseNumber,
            load.TrailerPlates, loadingPlace);
    }

    /// <summary>
    /// Primeiro endereço de ENTREGA (tipo "S") pela ordem do nome — a convenção do <c>WarehouseService</c> do SAP —,
    /// como logradouro, número, bairro e cidade/UF. Sem endereço de entrega, nada.
    /// </summary>
    private static string? FormatAddress(IEnumerable<AddressModel> addresses)
    {
        var address = addresses.Where(a => a.AdresType == "S").OrderBy(a => a.AddressName).FirstOrDefault();
        if (address is null) return null;

        var parts = new[] { address.Street, address.StreetNumber, address.Block, JoinPlace(null, address.City, address.State) }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!.Trim());

        var text = string.Join(", ", parts);
        return text.Length == 0 ? null : text;
    }

    /// <summary>"nome, cidade/UF", omitindo o que faltar.</summary>
    private static string? JoinPlace(string? name, string? city, string? state)
    {
        var cityState = string.Join("/", new[] { city, state }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        var text = string.Join(", ", new[] { name, cityState }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        return text.Length == 0 ? null : text;
    }
}
