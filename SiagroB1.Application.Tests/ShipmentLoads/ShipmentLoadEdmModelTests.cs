using Microsoft.OData.Edm;
using Microsoft.OData.ModelBuilder;
using SiagroB1.Domain.Entities;
using SiagroB1.Web.ODataConfig;

namespace SiagroB1.Application.Tests.ShipmentLoads;

/// <summary>
/// O EDM real do serviço, montado pelo mesmo <c>ConfigureODataEntities</c> que o Program usa.
/// Propriedade [NotMapped] fora do EDM não existe para a tela: o $select devolve 400 e o
/// binding do UI5 estoura em tempo de execução.
/// </summary>
public class ShipmentLoadEdmModelTests
{
    private static IEdmModel Model()
    {
        var builder = new ODataConventionModelBuilder();
        builder.ConfigureODataEntities();

        return builder.GetEdmModel();
    }

    private static IEdmEntityType EntityType(string name) => Model()
        .SchemaElements
        .OfType<IEdmEntityType>()
        .Single(t => t.Name == name);

    [Fact]
    public void ShipmentLoads_and_movements_are_exposed_as_entity_sets()
    {
        var container = Model().EntityContainer;

        Assert.NotNull(container.FindEntitySet("ShipmentLoads"));
        Assert.NotNull(container.FindEntitySet("ShipmentLoadMovements"));
    }

    [Fact]
    public void ShipmentLoads_exposes_the_trailer_plates_and_the_actions_accept_them()
    {
        var properties = EntityType(nameof(ShipmentLoad)).Properties().Select(p => p.Name).ToArray();
        Assert.Contains(nameof(ShipmentLoad.TrailerPlates), properties);

        foreach (var name in new[] { "ShipmentLoadsCreate", "ShipmentLoadsUpdate" })
        {
            var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == name);
            Assert.Contains(action.Parameters, p => p.Name == "TrailerPlates");
        }
    }

    [Fact]
    public void ShipmentLoads_exposes_the_derived_balance()
    {
        // [NotMapped] tira a propriedade do banco E do EDM — o ODataConventionModelBuilder
        // enxerga o atributo. Sem AddProperty explícito, $select=AvailableQuantity dá 400.
        var properties = EntityType(nameof(ShipmentLoad)).Properties().Select(p => p.Name).ToArray();

        Assert.Contains(nameof(ShipmentLoad.AvailableQuantity), properties);
        Assert.Contains(nameof(ShipmentLoad.IsFullyInvoiced), properties);
    }

    /// <summary>
    /// GAC-1170 — o grid "Documentos de Saída" do detalhe da carga binda estas três derivadas.
    /// </summary>
    [Fact]
    public void SalesInvoices_exposes_the_derived_sales_contract_columns()
    {
        var properties = EntityType(nameof(SalesInvoice)).Properties().Select(p => p.Name).ToArray();

        Assert.Contains(nameof(SalesInvoice.SalesContractCode), properties);
        Assert.Contains(nameof(SalesInvoice.SalesContractComplement), properties);
        Assert.Contains(nameof(SalesInvoice.SalesContractFreightCostStandard), properties);
        // GAC-1195: descarga e conferência no grid da carga.
        Assert.Contains(nameof(SalesInvoice.EffectiveQuantity), properties);
        Assert.Contains(nameof(SalesInvoice.TicketDeliveredQuantity), properties);
        Assert.Contains(nameof(SalesInvoice.DeliveredQuantity), properties);
        Assert.Contains(nameof(SalesInvoice.IsDischarged), properties);
        Assert.Contains(nameof(SalesInvoice.IsDeliveryClosed), properties);
    }

    [Theory]
    [InlineData("ShipmentLoadsAttachTransactions")]
    [InlineData("ShipmentLoadsDetachTransactions")]
    public void The_shipment_link_actions_take_a_collection_of_transaction_keys(string actionName)
    {
        // CollectionParameter<Guid> não tem precedente neste EDM — este teste é a validação
        // barata do que o plano manda conferir contra o $metadata. Migrou de
        // ShipmentLoadsCreate junto com o parâmetro: a criação deixou de conhecer romaneio
        // quando a carga passou a nascer do planejamento da Logística.
        var action = Model()
            .SchemaElements
            .OfType<IEdmAction>()
            .Single(a => a.Name == actionName);

        var parameter = action.Parameters.Single(p => p.Name == "StorageTransactionKeys");

        Assert.True(parameter.Type.IsCollection());
        Assert.Equal("Edm.Guid", parameter.Type.AsCollection().ElementType().FullName());
    }

    /// <summary>
    /// O formulário da Logística tem muitos campos opcionais, e um parâmetro que falte no EDM
    /// derruba a action inteira com um 500 de corpo vazio.
    /// </summary>
    [Theory]
    [InlineData("ShipmentLoadsCreate")]
    [InlineData("ShipmentLoadsUpdate")]
    public void The_logistics_form_actions_expose_every_field(string actionName)
    {
        var action = Model()
            .SchemaElements
            .OfType<IEdmAction>()
            .Single(a => a.Name == actionName);

        var parameters = action.Parameters.Select(p => p.Name).ToList();

        Assert.Contains("BranchCode", parameters);
        Assert.Contains("TruckCode", parameters);
        Assert.Contains("TruckDriverCode", parameters);
        Assert.Contains("CarrierCardCode", parameters);
        Assert.Contains("CarrierName", parameters);
        Assert.Contains("ItemCode", parameters);
        Assert.Contains("UnitOfMeasureCode", parameters);
        Assert.Contains("WarehouseCode", parameters);
        Assert.Contains("CardCode", parameters);
        Assert.Contains("HasExcess", parameters);
        Assert.Contains("FreightPrice", parameters);
        Assert.Contains("Comments", parameters);

        // Edm.Double, NUNCA Edm.Decimal: decimal faz parse para string no cliente e o backend
        // devolve 400 que não nomeia o campo.
        var freight = action.Parameters.Single(p => p.Name == "FreightPrice");
        Assert.Equal("Edm.Double", freight.Type.Definition.FullTypeName());
    }
    [Fact]
    public void SalesShipmentReleasesGetAvailable_can_include_contracts_without_balance()
    {
        // O parâmetro é o escape do filtro de saldo do contrato. Ele existe justamente para
        // a lista não virar a trava que a decisão de 21/08/2026 removeu do serviço.
        var function = Model()
            .SchemaElements
            .OfType<IEdmFunction>()
            .Single(f => f.Name == "SalesShipmentReleasesGetAvailable");

        var parameter = function.Parameters
            .SingleOrDefault(p => p.Name == "IncludeContractsWithoutBalance");

        Assert.NotNull(parameter);
        Assert.Equal("Edm.Boolean", parameter!.Type.FullName());

        // Opcional (IEdmOptionalParameter), nao anulavel: e o que mantem valida a rota de um
        // parametro so, que continua declarada no controller.
        Assert.IsAssignableFrom<IEdmOptionalParameter>(parameter);
    }

    /// <summary>
    /// O terceiro termo do saldo precisa existir no EDM: as duas telas mostram a quantidade
    /// devolvida ao armazém, e sem a propriedade o $select devolve 400.
    /// </summary>
    [Fact]
    public void ShipmentLoads_exposes_the_returned_to_warehouse_quantity()
    {
        var properties = EntityType(nameof(ShipmentLoad)).Properties().Select(p => p.Name).ToArray();

        Assert.Contains(nameof(ShipmentLoad.ReturnedToWarehouseQuantity), properties);
    }

    /// <summary>
    /// A ação de recusa: arrays PARALELOS de chaves e quantidades.
    /// </summary>
    [Fact]
    public void ShipmentLoadsRefuse_takes_parallel_collections_of_keys_and_quantities()
    {
        var action = Model()
            .SchemaElements
            .OfType<IEdmAction>()
            .Single(a => a.Name == "ShipmentLoadsRefuse");

        var parameters = action.Parameters.Select(p => p.Name).ToArray();

        Assert.Contains("Key", parameters);
        Assert.Contains("SalesInvoiceKeys", parameters);
        Assert.Contains("Quantities", parameters);
        Assert.Contains("Destination", parameters);
        Assert.Contains("DestinationWarehouseCode", parameters);
        Assert.Contains("Reason", parameters);

        Assert.Equal(
            "Collection(Edm.Guid)",
            action.Parameters.Single(p => p.Name == "SalesInvoiceKeys").Type.Definition.FullTypeName());

        // ⚠️ Collection(Edm.Double), NUNCA Edm.Decimal: decimal faz o cliente serializar o
        // número como string e o backend devolve 400 que não nomeia o campo.
        Assert.Equal(
            "Collection(Edm.Double)",
            action.Parameters.Single(p => p.Name == "Quantities").Type.Definition.FullTypeName());

        // Destination é string ("Rebilling" | "Warehouse" | "Transshipment"), não enum: não há
        // precedente de enum em parâmetro de action neste EDM.
        Assert.Equal(
            "Edm.String",
            action.Parameters.Single(p => p.Name == "Destination").Type.Definition.FullTypeName());

        // Só o armazém é opcional — ele não se aplica ao destino de refaturamento.
        Assert.IsAssignableFrom<IEdmOptionalParameter>(
            action.Parameters.Single(p => p.Name == "DestinationWarehouseCode"));
    }

    /// <summary>
    /// GAC-1213: o motivo da quebra é opcional no EDM (os outros destinos não o enviam) e viaja
    /// como string com o NOME do enum. Declarado obrigatório, a ação sem ele cai no 400 do reader.
    /// </summary>
    [Fact]
    public void ShipmentLoadsRefuse_declares_the_transit_loss_reason_as_an_optional_string()
    {
        var action = Model()
            .SchemaElements
            .OfType<IEdmAction>()
            .Single(a => a.Name == "ShipmentLoadsRefuse");

        var parameter = action.Parameters.Single(p => p.Name == "TransitLossReason");

        Assert.Equal("Edm.String", parameter.Type.Definition.FullTypeName());
        Assert.IsAssignableFrom<IEdmOptionalParameter>(parameter);
    }

    [Fact]
    public void The_transit_loss_fields_are_exposed_to_the_screens()
    {
        Assert.Contains(
            nameof(ShipmentLoad.TransitLossQuantity),
            EntityType(nameof(ShipmentLoad)).Properties().Select(p => p.Name));
        Assert.Contains(
            nameof(StorageTransaction.TransitLossReason),
            EntityType(nameof(StorageTransaction)).Properties().Select(p => p.Name));
        Assert.Contains(
            nameof(SalesInvoice.RefusalStorageTransactionKey),
            EntityType(nameof(SalesInvoice)).Properties().Select(p => p.Name));
    }

    [Fact]
    public void ShipmentLoadsGetRefusableDocuments_is_a_function_returning_a_collection()
    {
        var function = Model()
            .SchemaElements
            .OfType<IEdmFunction>()
            .Single(f => f.Name == "ShipmentLoadsGetRefusableDocuments");

        Assert.Equal(
            "Edm.Guid",
            function.Parameters.Single(p => p.Name == "Key").Type.Definition.FullTypeName());

        Assert.True(function.ReturnType.IsCollection());
    }

    /// <summary>GAC-1226 — lista de invoices do SAP vinculáveis à carga.</summary>
    [Fact]
    public void ShipmentLoadsGetLinkableSapInvoices_is_a_function_returning_a_collection()
    {
        var function = Model()
            .SchemaElements
            .OfType<IEdmFunction>()
            .Single(f => f.Name == "ShipmentLoadsGetLinkableSapInvoices");

        Assert.Equal(
            "Edm.Guid",
            function.Parameters.Single(p => p.Name == "Key").Type.Definition.FullTypeName());
        // Datas como string aaaa-mm-dd: mesmo padrão de PurchaseDischargesList, sem fuso.
        Assert.Equal(
            "Edm.String",
            function.Parameters.Single(p => p.Name == "DateFrom").Type.Definition.FullTypeName());
        Assert.Equal(
            "Edm.String",
            function.Parameters.Single(p => p.Name == "DateTo").Type.Definition.FullTypeName());
        Assert.True(function.ReturnType.IsCollection());
        Assert.Equal(
            "SiagroB1.Domain.Dtos.SapLinkableInvoiceDto",
            function.ReturnType.AsCollection().ElementType().FullName());
    }

    /// <summary>GAC-1226 — ação que vincula a NF do SAP à carga.</summary>
    [Fact]
    public void ShipmentLoadsLinkSapInvoice_is_an_action_with_key_doc_entries_and_release()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "ShipmentLoadsLinkSapInvoice");

        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "Key").Type.FullName());
        var entries = action.Parameters.Single(p => p.Name == "SapDocEntries").Type;
        Assert.True(entries.IsCollection());
        Assert.Equal("Edm.Int32", entries.AsCollection().ElementType().FullName());
        Assert.DoesNotContain(action.Parameters, p => p.Name == "SapDocEntry");
        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "SalesShipmentReleaseKey").Type.FullName());
    }

    [Fact]
    public void Comments_and_change_logs_are_exposed_as_entity_sets()
    {
        var container = Model().EntityContainer;

        Assert.NotNull(container.FindEntitySet("ShipmentLoadsComments"));
        Assert.NotNull(container.FindEntitySet("ShipmentLoadsChangeLogs"));
    }

    [Theory]
    [InlineData("ShipmentLoadsCommentCreate")]
    [InlineData("ShipmentLoadsCommentUpdate")]
    [InlineData("ShipmentLoadsCommentDelete")]
    public void Comment_actions_are_declared(string actionName)
    {
        Assert.Single(Model().SchemaElements.OfType<IEdmAction>().Where(a => a.Name == actionName));
    }

    [Fact]
    public void The_create_action_takes_the_load_key_and_the_text()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>()
            .Single(a => a.Name == "ShipmentLoadsCommentCreate");

        var parameters = action.Parameters.Select(p => p.Name).ToArray();

        // LoadKey, e nao Key: Key e a chave do COMENTARIO nas outras duas.
        Assert.Contains("LoadKey", parameters);
        Assert.Contains("Text", parameters);
    }
    /// <summary>GAC-1175 — as quatro operações da carga de remoção.</summary>
    [Theory]
    [InlineData("ShipmentLoadsComplete")]
    [InlineData("ShipmentLoadsReopen")]
    public void Removal_load_actions_are_declared(string actionName)
    {
        Assert.Single(Model().SchemaElements.OfType<IEdmAction>().Where(a => a.Name == actionName));
    }

    /// <summary>
    /// O tipo da carga é escolhido na criação e imutável: sai no Create e NÃO no Update.
    /// Como todo enum em parâmetro de action neste projeto, viaja como string.
    /// </summary>
    [Fact]
    public void LoadType_is_a_string_parameter_of_create_only()
    {
        var actions = Model().SchemaElements.OfType<IEdmAction>().ToArray();

        var create = actions.Single(a => a.Name == "ShipmentLoadsCreate");
        var update = actions.Single(a => a.Name == "ShipmentLoadsUpdate");

        var loadType = create.Parameters.Single(p => p.Name == "LoadType");
        Assert.Equal("Edm.String", loadType.Type.FullName());

        Assert.DoesNotContain(update.Parameters, p => p.Name == "LoadType");
    }

    /// <summary>
    /// GAC-1175: a lista e o filtro de tipo leem <c>LoadType</c> do EDM.
    /// </summary>
    [Fact]
    public void ShipmentLoads_exposes_the_load_type()
    {
        var properties = EntityType(nameof(ShipmentLoad)).Properties().Select(p => p.Name).ToArray();

        Assert.Contains(nameof(ShipmentLoad.LoadType), properties);
    }

    /// <summary>
    /// GAC-1171 (rateio): a Descarregada é derivada dos tickets. As actions manuais e a marca saíram
    /// do EDM — uma tela velha que as chamasse levaria 404, e não um status errado.
    /// </summary>
    [Theory]
    [InlineData("ShipmentLoadsMarkDischarged")]
    [InlineData("ShipmentLoadsUndoDischarged")]
    public void The_manual_discharged_actions_are_gone(string actionName)
    {
        Assert.DoesNotContain(Model().SchemaElements.OfType<IEdmAction>(), a => a.Name == actionName);
    }

    [Fact]
    public void The_discharged_status_stays_in_the_edm_without_the_manual_mark()
    {
        Assert.Null(EntityType("ShipmentLoad").FindProperty("IsDischarged"));

        var status = Model().SchemaElements.OfType<IEdmEnumType>().Single(t => t.Name == "ShipmentLoadStatus");
        Assert.Contains(status.Members, m => m.Name == "Discharged");
    }

    [Fact]
    public void Ship_action_takes_the_load_release_and_weight()
    {
        var action = Model().SchemaElements.OfType<IEdmAction>().Single(a => a.Name == "ShipmentLoadsShip");

        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "Key").Type.FullName());
        Assert.Equal("Edm.Guid", action.Parameters.Single(p => p.Name == "ShipmentReleaseKey").Type.FullName());
        Assert.Equal("Edm.Double", action.Parameters.Single(p => p.Name == "GrossWeight").Type.FullName());
        Assert.Equal("Edm.DateTimeOffset", action.Parameters.Single(p => p.Name == "TransactionDate").Type.FullName());
    }
}
