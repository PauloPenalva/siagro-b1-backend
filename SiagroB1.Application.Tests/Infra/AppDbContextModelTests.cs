using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Tests.Infra;

public class AppDbContextModelTests
{
    /// <summary>
    /// Materializa o modelo relacional com o provider SqlServer. Nenhuma conexão é aberta —
    /// é só para inspecionar o mapeamento.
    /// </summary>
    private static AppDbContext ModelOnlyContext() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=model-inspection-only;Database=none")
            .Options);

    [Fact]
    public void DeliveryDifference_IsStoredComputedColumn()
    {
        // A Diferença é derivada e mantida pelo SQL Server. Se alguém trocar isso por coluna
        // comum sem atualizar os serviços que escrevem Quantity/DeliveredQuantity, a tela de
        // conferência passa a mostrar número defasado — este teste é a trava.
        // Sob EF InMemory a computed column não é avaliada (o valor fica 0), então o
        // comportamento não dá para exercitar em teste; só o mapeamento.
        using var context = ModelOnlyContext();

        var property = context.Model
            .FindEntityType(typeof(SalesInvoiceItem))!
            .FindProperty(nameof(SalesInvoiceItem.DeliveryDifference))!;

        Assert.Equal(
            "CASE WHEN [DeliveredQuantity] = 0 AND [DeliveryStatus] = 0 THEN 0 " +
            "ELSE [DeliveredQuantity] - ([Quantity] - [ReturnedQuantityAtDelivery]) END",
            property.GetComputedColumnSql());
        Assert.True(property.GetIsStored());
    }

    [Fact]
    public void FiscalCoverageLinks_has_the_table_the_filtered_unique_index_and_restrict_foreign_keys()
    {
        using var context = ModelOnlyContext();
        var entity = context.Model.FindEntityType(typeof(FiscalCoverageLink))!;

        Assert.Equal("FISCAL_COVERAGE_LINKS", entity.GetTableName());

        var unique = entity.GetIndexes().Single(i => i.IsUnique && i.Properties.Any(p => p.Name == "SalesInvoiceItemKey"));
        Assert.Equal(
            ["SalesInvoiceItemKey", "DeliveryItemKey", "SalesContractKey", "ShipmentLoadKey"],
            unique.Properties.Select(p => p.Name));
        Assert.Equal("[Status] <> 2 AND [Origin] = 0 AND [Side] = 0", unique.GetFilter());
        Assert.Equal(FiscalCoverageSide.Sale, entity.FindProperty(nameof(FiscalCoverageLink.Side))!.GetDefaultValue());

        var simple = entity.GetIndexes().Where(i => !i.IsUnique).Select(i => i.Properties.Single().Name);
        Assert.Contains("DeliveryItemKey", simple);
        Assert.Contains("SalesContractKey", simple);
        Assert.Contains("ShipmentLoadKey", simple);

        Assert.All(entity.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
    }

    [Fact]
    public void FiscalCoverageLinks_has_purchase_columns_check_and_purchase_unique_index()
    {
        using var context = ModelOnlyContext();
        var entity = context.Model.FindEntityType(typeof(FiscalCoverageLink))!;

        var purchaseUnique = entity.GetIndexes().Single(i => i.IsUnique && i.GetFilter()!.Contains("[Side] = 1"));
        Assert.Equal(["PurchaseInvoiceItemKey", "StorageTransactionKey", "PurchaseContractKey"], purchaseUnique.Properties.Select(p => p.Name));
        Assert.Equal("[Side] = 1 AND [Status] <> 2 AND [Origin] = 0", purchaseUnique.GetFilter());

        var simple = entity.GetIndexes().Where(i => !i.IsUnique).Select(i => i.Properties.Single().Name);
        Assert.Equivalent(new[]
        {
            "DeliveryItemKey", "SalesContractKey", "ShipmentLoadKey",
            "PurchaseInvoiceItemKey", "PurchaseContractKey", "StorageTransactionKey",
        }, simple);

        Assert.All(entity.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
        Assert.Equal(7, entity.GetForeignKeys().Count());

        // O modelo de execução não guarda CHECK; o de design (o que a migration lê) guarda.
        var designEntity = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(FiscalCoverageLink))!;
        var check = Assert.Single(designEntity.GetCheckConstraints());
        Assert.Equal("CK_FISCAL_COVERAGE_LINKS_Side", check.Name);
        Assert.Equal(
            "([Side] = 0 AND [SalesContractKey] IS NOT NULL AND [DeliveryItemKey] IS NOT NULL AND [PurchaseInvoiceItemKey] IS NULL AND [PurchaseContractKey] IS NULL AND [StorageTransactionKey] IS NULL) " +
            "OR ([Side] = 1 AND [PurchaseInvoiceItemKey] IS NOT NULL AND [PurchaseContractKey] IS NOT NULL AND [SalesInvoiceItemKey] IS NULL AND [SalesContractKey] IS NULL AND [DeliveryItemKey] IS NULL AND [ShipmentLoadKey] IS NULL)",
            check.Sql);
    }

    [Fact]
    public void PurchaseCoveragePlans_has_table_unique_index_and_cascade_only_on_line()
    {
        using var context = ModelOnlyContext();
        var entity = context.Model.FindEntityType(typeof(PurchaseCoveragePlan))!;

        Assert.Equal("PURCHASE_COVERAGE_PLANS", entity.GetTableName());

        var unique = entity.GetIndexes().Single(i => i.IsUnique);
        Assert.Equal(["PurchaseInvoiceItemKey", "PurchaseContractKey", "StorageTransactionKey"], unique.Properties.Select(p => p.Name));
        Assert.Null(unique.GetFilter());

        var foreignKeys = entity.GetForeignKeys().ToDictionary(fk => fk.Properties.Single().Name, fk => fk.DeleteBehavior);
        Assert.Equal(3, foreignKeys.Count);
        Assert.Equal(DeleteBehavior.Cascade, foreignKeys["PurchaseInvoiceItemKey"]);
        Assert.Equal(DeleteBehavior.Restrict, foreignKeys["PurchaseContractKey"]);
        Assert.Equal(DeleteBehavior.Restrict, foreignKeys["StorageTransactionKey"]);

        Assert.Equal("DECIMAL(18,3)", entity.FindProperty(nameof(PurchaseCoveragePlan.Quantity))!.GetColumnType());
        Assert.Equal("DECIMAL(18,2)", entity.FindProperty(nameof(PurchaseCoveragePlan.Amount))!.GetColumnType());
    }

    [Fact]
    public void SapIntegrationSettings_coverage_defaults_cover_old_rows()
    {
        using var context = ModelOnlyContext();
        var entity = context.Model.FindEntityType(typeof(SapIntegrationSettings))!;

        Assert.Equal(true, entity.FindProperty(nameof(SapIntegrationSettings.CoverageRequireSameItem))!.GetDefaultValue());
        Assert.Equal(24, entity.FindProperty(nameof(SapIntegrationSettings.NfeCancellationDeadlineHours))!.GetDefaultValue());
        Assert.Equal(false, entity.FindProperty(nameof(SapIntegrationSettings.PurchaseCoverageEnabled))!.GetDefaultValue() ?? false);
        Assert.True(entity.FindProperty(nameof(SapIntegrationSettings.PurchaseCoverageStartDate))!.IsNullable);
    }

    [Fact]
    public void AllColumnTypes_HaveBalancedParentheses()
    {
        // Guarda contra TypeName malformado como "DECIMAL(18,3) DEFAULT 0)" —
        // parêntese sobrando gera DDL inválido e obriga edição manual de migrations.
        // Usa o provider SqlServer apenas para materializar o modelo relacional;
        // nenhuma conexão é aberta.
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=model-inspection-only;Database=none")
            .Options;

        using var context = new AppDbContext(options);

        // Inspeciona a annotation crua (o que o snapshot/migrations serializam),
        // não GetColumnType() — o type mapper normaliza e esconderia o defeito
        var malformed = context.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties(), (e, p) => new
            {
                Entity = e.ClrType.Name,
                Property = p.Name,
                ColumnType = (string?)p.FindAnnotation("Relational:ColumnType")?.Value,
            })
            .Where(x => x.ColumnType != null
                        && x.ColumnType.Count(c => c == '(') != x.ColumnType.Count(c => c == ')'))
            .Select(x => $"{x.Entity}.{x.Property}: \"{x.ColumnType}\"")
            .ToList();

        Assert.True(malformed.Count == 0,
            "Colunas com tipo malformado (parênteses desbalanceados):\n" + string.Join("\n", malformed));
    }

    [Fact]
    public void ShipmentReleaseGeneratedByStorageTransaction_IsNotPairedWithTransactions()
    {
        // As duas relações entre SHIPMENT_RELEASES e STORAGE_TRANSACTIONS têm significados
        // OPOSTOS: Transactions são os romaneios que CONSOMEM a liberação;
        // GeneratedByStorageTransaction é o romaneio de devolução que a CRIOU.
        // Se a convenção do EF parear a segunda com a coleção Transactions, o romaneio tipo 12
        // passa a contar como romaneio da liberação — e como ele entra SUBTRAINDO no eixo de
        // venda de CalculateShippedAsync, o saldo da liberação nasce NEGATIVO e a Expedição de
        // Grãos oferece o dobro do grão que voltou. Falha silenciosa; este teste é a trava.
        using var context = ModelOnlyContext();

        var releaseType = context.Model.FindEntityType(typeof(ShipmentRelease))!;

        var generatedBy = releaseType
            .GetForeignKeys()
            .Single(fk => fk.Properties.Any(p =>
                p.Name == nameof(ShipmentRelease.GeneratedByStorageTransactionKey)));

        Assert.Equal(typeof(StorageTransaction), generatedBy.PrincipalEntityType.ClrType);

        // Sem coleção inversa: o romaneio não navega de volta para a liberação que gerou.
        Assert.Null(generatedBy.PrincipalToDependent);
        Assert.Equal(
            nameof(ShipmentRelease.GeneratedByStorageTransaction),
            generatedBy.DependentToPrincipal!.Name);

        // E a coleção Transactions continua sendo alimentada pela OUTRA ponta.
        var consuming = context.Model
            .FindEntityType(typeof(StorageTransaction))!
            .GetForeignKeys()
            .Single(fk => fk.Properties.Any(p =>
                p.Name == nameof(StorageTransaction.ShipmentReleaseKey)));

        Assert.Equal(
            nameof(ShipmentRelease.Transactions),
            consuming.PrincipalToDependent!.Name);
    }

    [Fact]
    public void SalesInvoiceDivergence_MapsTableCascadeFkAndFilteredUniqueIndex()
    {
        // Documento Pendente excluído leva o registro junto (Cascade); só UMA divergência aberta por
        // documento — a anulada libera o índice filtrado para um novo vínculo.
        using var context = ModelOnlyContext();

        var entity = context.Model.FindEntityType(typeof(SalesInvoiceDivergence))!;
        Assert.Equal("SALES_INVOICE_DIVERGENCES", entity.GetTableName());

        var invoiceFk = entity.GetForeignKeys().Single(fk => fk.PrincipalEntityType.ClrType == typeof(SalesInvoice));
        Assert.Equal(DeleteBehavior.Cascade, invoiceFk.DeleteBehavior);

        var loadFk = entity.GetForeignKeys().Single(fk => fk.PrincipalEntityType.ClrType == typeof(ShipmentLoad));
        Assert.Equal(DeleteBehavior.NoAction, loadFk.DeleteBehavior);

        var unique = entity.GetIndexes().Single(i =>
            i.IsUnique && i.Properties.Single().Name == nameof(SalesInvoiceDivergence.SalesInvoiceKey));
        Assert.Equal("[Status] = 0", unique.GetFilter());
    }

    [Fact]
    public void PurchaseInvoice_SapDocEntry_HasTwoUniqueFilteredIndexes_SplitByIsNfeReturn()
    {
        // GAC-1226 fatia 5: OPCH e ORPC têm numeração própria no SAP; o filtro do índice do SQL Server não aceita OR,
        // então a divisão é pela coluna IsNfeReturn.
        using var context = ModelOnlyContext();

        var indexes = context.Model.FindEntityType(typeof(PurchaseInvoice))!.GetIndexes()
            .Where(x => x.Properties.Select(p => p.Name).SequenceEqual([nameof(PurchaseInvoice.SapDocEntry)]))
            .ToDictionary(x => x.GetDatabaseName()!);

        Assert.Equal(2, indexes.Count);
        var normal = indexes["IX_PURCHASE_INVOICES_SapDocEntry"];
        var ret = indexes["IX_PURCHASE_INVOICES_SapDocEntry_Return"];
        Assert.True(normal.IsUnique);
        Assert.True(ret.IsUnique);
        Assert.Equal("[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [IsNfeReturn] = 0", normal.GetFilter());
        Assert.Equal("[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [IsNfeReturn] = 1", ret.GetFilter());
        Assert.Equal(AppDbContext.PurchaseReturnSapDocEntryIndexName, ret.GetDatabaseName());
    }

    [Fact]
    public void ReceivedDfes_has_addon_columns_and_index()
    {
        using var context = ModelOnlyContext();
        // O modelo de design: o de execução não guarda as colunas INCLUDE.
        var entity = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(ReceivedDfe))!;

        IIndex Index(params string[] columns) =>
            entity.GetIndexes().Single(i => i.Properties.Select(p => p.Name).SequenceEqual(columns));

        // O INCLUDE leva o filtro do rodízio; sem ele o SQL Server varre a tabela.
        var index = Index(nameof(ReceivedDfe.AddonDocumentId));
        Assert.Equal(["Source", "SapDocEntry", "SapIsDraft", "PurchaseInvoiceDocEntry", "Situation"], index.GetIncludeProperties());
        // A caixa: a ordem da tela (emissão decrescente) sem Sort.
        var inbox = Index("Source", "ManifestationStatus", "BranchCode", "IssueDate");
        Assert.Equal([false, false, false, true], inbox.IsDescending);
        Assert.Equal(["Situation"], inbox.GetIncludeProperties());
        var entered = Index(nameof(ReceivedDfe.PurchaseInvoiceDocEntry));
        Assert.Equal(["Source", "CoverageSituation", "FutureDeliveryRole"], entered.GetIncludeProperties());
        // Índice filtrado exigiria QUOTED_IDENTIFIER de todo SQL cru que grave na tabela.
        Assert.All([index, inbox, entered], i => Assert.True(!i.IsUnique && i.GetFilter() is null));

        // Os padrões deixam as linhas já existentes do STANDALONE como estão.
        Assert.Equal(ReceivedDfeSource.Sefaz, entity.FindProperty(nameof(ReceivedDfe.Source))!.GetDefaultValue());
        Assert.Equal(ReceivedDfeCoverageSituation.None,
            entity.FindProperty(nameof(ReceivedDfe.CoverageSituation))!.GetDefaultValue());
        Assert.Equal(false, entity.FindProperty(nameof(ReceivedDfe.SapIsDraft))!.GetDefaultValue());

        string Type(string name) => entity.FindProperty(name)!.GetColumnType();
        Assert.Equal("VARCHAR(3)", Type(nameof(ReceivedDfe.Series)));
        Assert.Equal("VARCHAR(10)", Type(nameof(ReceivedDfe.Cfop)));
        Assert.Equal("VARCHAR(200)", Type(nameof(ReceivedDfe.OperationNature)));
        Assert.Equal("VARCHAR(15)", Type(nameof(ReceivedDfe.CardCode)));
        Assert.Equal("VARCHAR(100)", Type(nameof(ReceivedDfe.SapPostedBy)));
    }

    [Fact]
    public void SapReceivedDocumentSyncState_is_mapped()
    {
        using var context = ModelOnlyContext();
        var entity = context.Model.FindEntityType(typeof(SapReceivedDocumentSyncState))!;

        Assert.Equal("SAP_RECEIVED_DOCUMENT_SYNC_STATE", entity.GetTableName());
        var key = entity.FindPrimaryKey()!.Properties.Single();
        Assert.Equal(nameof(SapReceivedDocumentSyncState.Key), key.Name);
        Assert.Equal(ValueGenerated.Never, key.ValueGenerated);
        Assert.Equal("NVARCHAR(500)", entity.FindProperty(nameof(SapReceivedDocumentSyncState.LastError))!.GetColumnType());
        Assert.Equal(1, new SapReceivedDocumentSyncState().Key);
        Assert.NotNull(context.SapReceivedDocumentSyncStates);
    }

    [Fact]
    public void SapAddonCompany_is_mapped_with_the_addon_id_as_key()
    {
        using var context = ModelOnlyContext();
        var entity = context.Model.FindEntityType(typeof(SapAddonCompany))!;

        Assert.Equal("SAP_ADDON_COMPANIES", entity.GetTableName());
        var key = entity.FindPrimaryKey()!.Properties.Single();
        Assert.Equal(nameof(SapAddonCompany.CompanyId), key.Name);
        Assert.Equal(ValueGenerated.Never, key.ValueGenerated);
        Assert.Equal("VARCHAR(14)", entity.FindProperty(nameof(SapAddonCompany.BranchCode))!.GetColumnType());
        Assert.Equal("VARCHAR(14)", entity.FindProperty(nameof(SapAddonCompany.RecipientTaxId))!.GetColumnType());
    }
}
