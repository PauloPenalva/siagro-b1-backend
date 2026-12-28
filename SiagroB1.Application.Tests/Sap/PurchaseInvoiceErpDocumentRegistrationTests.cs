using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseFutureDelivery;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra;
using SiagroB1.Infra.Companies;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.Sap;
using SiagroB1.Web.Extensions;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// GAC-1226 fatia 3: a nota do Documento de Entrada no ERP é do modo — nula no STANDALONE, lançada no SAP em SAPB1 — e o
/// Confirmar resolve nos dois. O provider é montado de verdade (como em <see cref="SapFiscalAddonRegistrationTests"/>),
/// sem rede nem banco: só a montagem é exercitada.
/// </summary>
public class PurchaseInvoiceErpDocumentRegistrationTests
{
    private static ServiceProvider BuildProvider(string erp, Action<IServiceCollection> mode)
    {
        var dbName = $"purchase-erp-di-{Guid.NewGuid()}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        // Só para a montagem: nenhuma conexão é aberta.
        services.AddScoped<System.Data.IDbConnection>(_ => new Microsoft.Data.SqlClient.SqlConnection());
        services.AddSingleton<IConfiguration>(NfeTestSeed.Config(erp));
        services.AddScoped<ICompanyContext>(_ => new FakeCompanyContext());
        services.AddSingleton<ICompanyCatalog>(new FakeCompanyCatalog { DefaultCompanyCode = "0001" });
        services.AddScoped(_ => new AppDbContext(TestDb.Options(dbName)));
        services.AddScoped<SapErpDbContext>(_ => SapLookupTestContext.Create());
        services.AddScoped<UnitOfWork>(sp => new UnitOfWork(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<UnitOfWork>());
        services.AddSingleton<ISapServiceLayerClient>(new FakeSapServiceLayerClient());
        services.AddSingleton(new SapServiceLayerOptions("http://sl.local:50000/b1s/v2/", "SBO_X", "manager", "senha", false,
            "SBO_X"));
        services.AddScoped<SapDocumentRequestLog>();
        services.AddScoped<SapInvoiceDraftKeyLookup>();
        services.AddSingleton<ISapInvoiceSyncLock>(new InMemorySapInvoiceSyncLock());
        // Como o Program nos dois modos (o add-on fiscal configurado sobrepõe em SAPB1).
        services.AddScoped<ISapFiscalDocumentSource, NullSapFiscalDocumentSource>();
        mode(services);
        services.AddApplicationServices();
        // Depois do registro da aplicação: a trava de verdade abre conexão com o SQL Server.
        services.AddSingleton<NfeNumberReservationService>(new FakeNfeNumberReservationService());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public void Standalone_resolves_the_null_document()
    {
        using var provider = BuildProvider("STANDALONE", s => s.AddStandAloneServices());
        using var scope = provider.CreateScope();

        Assert.IsType<NullPurchaseInvoiceErpDocument>(scope.ServiceProvider.GetRequiredService<IPurchaseInvoiceErpDocument>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PurchaseInvoicesConfirmService>());
        Assert.Null(scope.ServiceProvider.GetService<SiagroB1.Application.Services.SAP.ReceivedDocuments.ReceivedDfeEntryPreviewService>());
        Assert.Null(scope.ServiceProvider.GetService<SiagroB1.Application.Services.SAP.ReceivedDocuments.ReceivedDfeAdoptService>());
        Assert.Null(scope.ServiceProvider.GetService<PurchaseInvoicesProducerEntryService>());
    }

    [Fact]
    public void Sapb1_resolves_the_sap_posting_its_reader_and_the_confirmation()
    {
        using var provider = BuildProvider("SAPB1", s => s.AddSapServices().AddSapPurchaseInvoiceDocument());
        using var scope = provider.CreateScope();

        Assert.IsType<SapPurchaseInvoicePostService>(scope.ServiceProvider.GetRequiredService<IPurchaseInvoiceErpDocument>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapPurchaseInvoiceReader>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PurchaseInvoicesConfirmService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SiagroB1.Application.Services.SAP.ReceivedDocuments.ReceivedDfeEntryPreviewService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SiagroB1.Application.Services.SAP.ReceivedDocuments.ReceivedDfeAdoptService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PurchaseInvoicesProducerEntryService>());
    }

    /// <summary>Fatia 4: em SAPB1 o DI resolve a regra do produtor rural e a entrega à porta SAP.</summary>
    [Fact]
    public void Sapb1_resolves_the_rural_producer_rule_and_hands_it_to_the_posting()
    {
        using var provider = BuildProvider("SAPB1", s => s.AddSapServices().AddSapPurchaseInvoiceDocument());
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapRuralProducerNoteRule>());
        var posting = (SapPurchaseInvoicePostService)scope.ServiceProvider.GetRequiredService<IPurchaseInvoiceErpDocument>();
        var field = typeof(SapPurchaseInvoicePostService).GetFields(System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic).Single(f => f.FieldType == typeof(SapRuralProducerNoteRule));
        Assert.NotNull(field.GetValue(posting));
    }

    /// <summary>Fatia 4 (Task 6): em SAPB1 o "Gerar contra-nota" recebe porta, leitor e sugestão pelo DI; no STANDALONE, nenhum.</summary>
    [Fact]
    public void Counter_note_create_service_receives_the_sap_collaborators_only_in_sapb1()
    {
        using (var sapb1 = BuildProvider("SAPB1", s => s.AddSapServices().AddSapPurchaseInvoiceDocument()))
        using (var scope = sapb1.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapCounterNoteWithholdingSuggestion>());
            var service = scope.ServiceProvider.GetRequiredService<PurchaseInvoicesCounterNoteCreateService>();
            foreach (var type in new[] { typeof(NfeIssuanceGate), typeof(SapPurchaseInvoiceReader), typeof(SapCounterNoteWithholdingSuggestion) })
                Assert.NotNull(Collaborator(service, type));
        }

        using (var standalone = BuildProvider("STANDALONE", s => s.AddStandAloneServices()))
        using (var scope = standalone.CreateScope())
        {
            Assert.Null(scope.ServiceProvider.GetService<SapCounterNoteWithholdingSuggestion>());
            var service = scope.ServiceProvider.GetRequiredService<PurchaseInvoicesCounterNoteCreateService>();
            Assert.Null(Collaborator(service, typeof(SapPurchaseInvoiceReader)));
            Assert.Null(Collaborator(service, typeof(SapCounterNoteWithholdingSuggestion)));
        }
    }

    /// <summary>
    /// Fatia 4 (Tasks 8 e 9) e fatia 5 (Task 9): a porta de emissão é do modo — Sefaz no STANDALONE; em SAPB1 o despachante,
    /// que entrega a devolução de compra ao serviço dela e o resto ao da contra-nota; os dois recebem o retorno da NF-e
    /// (leitura logo depois de emitir) pelo DI.
    /// </summary>
    [Theory]
    [InlineData("STANDALONE", typeof(SefazPurchaseInvoiceNfeIssuer))]
    [InlineData("SAPB1", typeof(SapPurchaseInvoiceNfeIssuerDispatcher))]
    public void Nfe_issuer_port_resolves_the_issuer_of_the_mode(string erp, Type expected)
    {
        using var provider = BuildProvider(erp, s =>
        {
            if (erp == "SAPB1") s.AddSapServices().AddSapPurchaseInvoiceDocument();
            else s.AddStandAloneServices();
        });
        using var scope = provider.CreateScope();

        var issuer = scope.ServiceProvider.GetRequiredService<IPurchaseInvoiceNfeIssuer>();
        Assert.IsType(expected, issuer);
        if (issuer is SapPurchaseInvoiceNfeIssuerDispatcher dispatcher)
        {
            var counterNote = Field<SapCounterNoteIssueService>(dispatcher)!;
            var purchaseReturn = Field<SapPurchaseReturnIssueService>(dispatcher)!;
            Assert.Same(counterNote, scope.ServiceProvider.GetRequiredService<SapCounterNoteIssueService>());
            Assert.Same(purchaseReturn, scope.ServiceProvider.GetRequiredService<SapPurchaseReturnIssueService>());
            Assert.NotNull(Field<SapCounterNoteStatusApplier>(counterNote));
            Assert.NotNull(Field<SapCounterNoteStatusApplier>(purchaseReturn));
            Assert.NotNull(Field<SapPurchaseReturnBalance>(purchaseReturn));
        }
    }

    private static T? Field<T>(object owner) => (T?)owner.GetType().GetFields(System.Reflection.BindingFlags.Instance |
        System.Reflection.BindingFlags.NonPublic).Single(f => f.FieldType == typeof(T)).GetValue(owner);

    /// <summary>GAC-1226 fatia 5: o controlador do último erro do Documento de Entrada monta nos dois modos.</summary>
    [Theory]
    [InlineData("STANDALONE")]
    [InlineData("SAPB1")]
    public void Last_error_controller_resolves_in_both_modes(string erp)
    {
        using var provider = BuildProvider(erp, s =>
        {
            if (erp == "SAPB1") s.AddSapServices().AddSapPurchaseInvoiceDocument();
            else s.AddStandAloneServices();
        });
        using var scope = provider.CreateScope();

        Assert.NotNull(ActivatorUtilities.CreateInstance<SiagroB1.Web.Functions.PurchaseInvoices.PurchaseInvoicesSapLastErrorController>(
            scope.ServiceProvider));
    }

    /// <summary>
    /// GAC-1226 A1, tarefa 13: a conversão da conciliação antiga monta nos dois modos e chega à gravação da configuração
    /// (parâmetro opcional: sem o registro, o DI passaria nulo e a conversão nunca rodaria).
    /// </summary>
    [Theory]
    [InlineData("STANDALONE")]
    [InlineData("SAPB1")]
    public void Settings_service_receives_the_purchase_coverage_conversion_in_both_modes(string erp)
    {
        using var provider = BuildProvider(erp, s =>
        {
            if (erp == "SAPB1") s.AddSapServices().AddSapPurchaseInvoiceDocument();
            else s.AddStandAloneServices();
        });
        using var scope = provider.CreateScope();

        var conversion = scope.ServiceProvider
            .GetRequiredService<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageConversionService>();
        var settings = scope.ServiceProvider.GetRequiredService<SapIntegrationSettingsService>();
        Assert.Same(conversion, Field<SiagroB1.Application.Services.PurchaseCoverage.PurchaseCoverageConversionService>(settings));
    }

    /// <summary>
    /// GAC-1226 parte B: as regras da entrega futura chegam a todos os serviços que as chamam nos dois modos (parâmetro
    /// opcional: sem o registro, o DI passaria nulo e nada seria validado); a regra do produtor rural, só em SAPB1.
    /// </summary>
    [Theory]
    [InlineData("STANDALONE")]
    [InlineData("SAPB1")]
    public void Purchase_invoice_services_receive_the_future_delivery_rules_in_both_modes(string erp)
    {
        using var provider = BuildProvider(erp, s =>
        {
            if (erp == "SAPB1") s.AddSapServices().AddSapPurchaseInvoiceDocument();
            else s.AddStandAloneServices();
        });
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;

        var rules = services.GetRequiredService<PurchaseFutureDeliveryRules>();
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesCreateService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesUpdateService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesConfirmService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesReverseConfirmService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesCancelService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesItemsCreateService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseInvoicesItemsUpdateService>()));
        Assert.Equal(erp == "SAPB1", Field<SapRuralProducerNoteRule>(rules) is not null);
        Assert.NotNull(Field<NfeNumberReservationService>(rules));

        // As ações do fiscal montam nos dois modos, com as mesmas regras (no STANDALONE recusam pela chave).
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseFutureDeliveryMarkMotherService>()));
        Assert.Same(rules, Field<PurchaseFutureDeliveryRules>(services.GetRequiredService<PurchaseFutureDeliverySetMotherService>()));
        Assert.NotNull(services.GetRequiredService<PurchaseFutureDeliveryCloseRemittancesService>());
    }

    private static object? Collaborator(PurchaseInvoicesCounterNoteCreateService service, Type type) =>
        typeof(PurchaseInvoicesCounterNoteCreateService).GetFields(System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).SingleOrDefault(f => f.FieldType == type)?.GetValue(service);

    /// <summary>
    /// Estornar, Cancelar e Excluir (Task 8) recebem a porta pelo DI: em SAPB1 tomam a trava do documento antes de ler
    /// (prova de que a porta SAP chegou); no STANDALONE, nenhuma trava.
    /// </summary>
    [Theory]
    [InlineData("SAPB1", 3)]
    [InlineData("STANDALONE", 0)]
    public async Task Reverse_cancel_and_delete_receive_the_port_of_the_mode(string erp, int expectedLocks)
    {
        using var provider = erp == "SAPB1"
            ? BuildProvider(erp, s => s.AddSapServices().AddSapPurchaseInvoiceDocument())
            : BuildProvider(erp, s => s.AddStandAloneServices());
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;
        var missing = Guid.NewGuid();

        await Assert.ThrowsAsync<Domain.Exceptions.NotFoundException>(() =>
            services.GetRequiredService<PurchaseInvoicesReverseConfirmService>().ExecuteAsync(missing, "tester"));
        await Assert.ThrowsAsync<Domain.Exceptions.NotFoundException>(() =>
            services.GetRequiredService<PurchaseInvoicesCancelService>().ExecuteAsync(missing, "tester"));
        await Assert.ThrowsAsync<Domain.Exceptions.NotFoundException>(() =>
            services.GetRequiredService<PurchaseInvoicesDeleteService>().ExecuteAsync(missing, "tester"));

        var locks = (FakeNfeNumberReservationService)services.GetRequiredService<NfeNumberReservationService>();
        Assert.Equal((expectedLocks, 0), (locks.LockAttempts, locks.LocksHeld));
    }

    [Fact]
    public void Sapb1_registration_does_not_leave_the_null_document()
    {
        var services = new ServiceCollection().AddSapServices().AddSapPurchaseInvoiceDocument().AddApplicationServices();

        Assert.Equal(typeof(SapPurchaseInvoicePostService),
            services.Last(d => d.ServiceType == typeof(IPurchaseInvoiceErpDocument)).ImplementationType);
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(NullPurchaseInvoiceErpDocument));
    }

    /// <summary>
    /// Task 9 (J3): em SAPB1 a limpeza de órfãos recebe pelo DI a trava do documento no parâmetro opcional — sem ela, a
    /// limpeza da nota de entrada rodaria sem trava em silêncio. O registro da limpeza é o de <c>Program.cs</c>.
    /// </summary>
    [Fact]
    public void Sapb1_orphan_cleaner_receives_the_document_lock()
    {
        Assert.Contains(new ServiceCollection().AddApplicationServices(),
            d => d.ServiceType == typeof(NfeNumberReservationService));

        using var provider = BuildProvider("SAPB1", s =>
        {
            s.AddSapServices().AddSapPurchaseInvoiceDocument();
            s.AddScoped<SapDraftOrphanCleaner>();
        });
        using var scope = provider.CreateScope();

        Assert.True(scope.ServiceProvider.GetRequiredService<SapDraftOrphanCleaner>().TakesDocumentLock);
    }

    /// <summary>Task 10: a sincronização do Documento de Entrada só existe em SAPB1.</summary>
    [Fact]
    public void Purchase_invoice_sync_exists_only_in_sapb1()
    {
        using (var sapb1 = BuildProvider("SAPB1", s => s.AddSapServices().AddSapPurchaseInvoiceDocument()))
        using (var scope = sapb1.CreateScope())
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<SapPurchaseInvoiceSyncService>());

        using (var standalone = BuildProvider("STANDALONE", s => s.AddStandAloneServices()))
        using (var scope = standalone.CreateScope())
            Assert.Null(scope.ServiceProvider.GetService<SapPurchaseInvoiceSyncService>());
    }

    /// <summary>Fatia 4 (Task 11): o retorno da NF-e da contra-nota resolve em SAPB1 (com o que a rodada lhe passa) e não existe no STANDALONE.</summary>
    [Theory]
    [InlineData("SAPB1")]
    [InlineData("STANDALONE")]
    public void Counter_note_status_applier_exists_only_in_sapb1(string erp)
    {
        using var provider = erp == "SAPB1"
            ? BuildProvider(erp, s => s.AddSapServices().AddSapPurchaseInvoiceDocument())
            : BuildProvider(erp, s => s.AddStandAloneServices());
        using var scope = provider.CreateScope();

        var applier = scope.ServiceProvider.GetService<SapCounterNoteStatusApplier>();
        if (erp == "SAPB1")
            Assert.NotNull(applier);
        else
            Assert.Null(applier);
    }

    /// <summary>Fatia 5 (Task 6): o "Devolver" resolve nos dois modos; só em SAPB1 recebe portão, regra do produtor e saldo do SAP.</summary>
    [Theory]
    [InlineData("SAPB1")]
    [InlineData("STANDALONE")]
    public void Nfe_return_create_service_receives_the_sap_balance_only_in_sapb1(string erp)
    {
        using var provider = erp == "SAPB1"
            ? BuildProvider(erp, s => s.AddSapServices().AddSapPurchaseInvoiceDocument())
            : BuildProvider(erp, s => s.AddStandAloneServices());
        using var scope = provider.CreateScope();

        var service = scope.ServiceProvider.GetRequiredService<PurchaseInvoicesNfeReturnCreateService>();
        object? Field(Type type) => typeof(PurchaseInvoicesNfeReturnCreateService).GetFields(
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .SingleOrDefault(f => f.FieldType == type)?.GetValue(service);

        Assert.NotNull(Field(typeof(NfeIssuanceGate)));
        if (erp == "SAPB1")
        {
            Assert.NotNull(Field(typeof(SapRuralProducerNoteRule)));
            Assert.NotNull(Field(typeof(SapPurchaseReturnBalance)));
        }
        else
        {
            Assert.Null(Field(typeof(SapPurchaseReturnBalance)));
        }
    }
}
