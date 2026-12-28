using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.Sap;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Entrega futura no lançamento da nota de entrada (GAC-1226 parte B, spec §10.1): o corpo do esboço que o SAP recebe.
/// </summary>
public class SapPurchaseInvoiceFutureDeliveryPostingTests
{
    /// <summary>Corpo que o Confirmar manda, com a referência aleatória do pedido trocada por "REF".</summary>
    private static async Task<string> ConfirmedBodyAsync(PurchaseInvoiceSapScenario s)
    {
        await s.ConfirmAsync();
        var draft = Assert.Single(s.Sap.CreatedDrafts);
        return Regex.Replace(B1SLayerServiceLayerClient.SerializeDraft(draft), "SIAGRO [^ ]+ DOC", "SIAGRO REF DOC");
    }

    /// <summary>O corpo de hoje do documento do cenário (aspas simples no lugar das duplas só para ler melhor).</summary>
    private static string OrdinaryBody(PurchaseInvoiceSapScenario s) => (
        "{'DocObjectCode':'oPurchaseInvoices','CardCode':'" + PurchaseNfeTestSeed.Supplier + "','BPL_IDAssignedToInvoice':1," +
        "'DocDate':'2026-11-30','SequenceCode':-2,'Comments':'SIAGRO REF DOC DE000123'," +
        "'TaxExtension':{'Incoterms':'1','NetWeight':1000,'GrossWeight':1000}," +
        "'DocumentLines':[{'ItemCode':'TRIGO','Quantity':1000,'UnitPrice':1.5,'WarehouseCode':'02','Usage':" + s.PurchaseUsage + "}]," +
        "'TaxDate':'2026-11-28','DocDueDate':'2026-11-30','SequenceSerial':992115,'SeriesString':'7','SequenceModel':'39'," +
        "'U_ChaveAcesso':'" + SapPurchaseInvoiceTestData.Key(SupplierTaxId, Series, Number) + "'}").Replace('\'', '"');

    private const int MotherDocEntry = 9001;
    private const string Refusal = "Lance a NF mãe no SAP antes da remessa.";

    private static string WithReserveMark(string body) => body.Replace("\"SequenceModel\":\"39\",",
        "\"SequenceModel\":\"39\",\"ReserveInvoice\":\"tYES\",");

    private static string WithMotherReference(string body) => body.Replace("\"SequenceModel\":\"39\",",
        "\"SequenceModel\":\"39\",\"DocumentReferences\":[{\"RefDocEntr\":9001,\"RefObjType\":\"rot_PurchaseInvoice\",\"LinkRefTyp\":\"lrt_00\"}],");

    private static async Task SwitchAsync(PurchaseInvoiceSapScenario s, bool purchaseCoverage)
    {
        s.Db.Context.SapIntegrationSettings.Add(new SapIntegrationSettings
        {
            Key = 1, FiscalCoverageEnabled = true, PurchaseCoverageEnabled = purchaseCoverage,
            PurchaseCoverageStartDate = new DateTime(2026, 1, 1),
        });
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
    }

    /// <summary>Uma NF mãe gravada e o documento do cenário apontando para ela como remessa.</summary>
    private static async Task RemittanceOfAsync(PurchaseInvoiceSapScenario s, int? motherDocEntry,
        InvoiceStatus motherStatus = InvoiceStatus.Confirmed)
    {
        var mother = new PurchaseInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = PurchaseNfeTestSeed.Supplier, CardName = "PRODUTOR RURAL TESTE",
            InvoiceNumber = "DE000001", InvoiceType = PurchaseInvoiceType.Normal, InvoiceStatus = motherStatus,
            FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother, SapDocEntry = motherDocEntry,
        };
        s.Db.Context.PurchaseInvoices.Add(mother);
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();
        await s.UpdateAsync(d =>
        {
            d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
            d.PurchaseInvoiceOriginKey = mother.Key;
        });
    }

    private static void AssertNoServiceLayerCall(PurchaseInvoiceSapScenario s)
    {
        Assert.Equal(0, s.Sap.CreateAttempts);
        Assert.Equal(0, s.Sap.PurchaseInvoiceLookups);
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Empty(s.Sap.ConvertedDrafts);
    }

    [Fact]
    public async Task Mother_is_posted_as_a_reserve_invoice()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);
        await s.UpdateAsync(d => d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother);

        Assert.Equal(WithReserveMark(OrdinaryBody(s)), await ConfirmedBodyAsync(s));
    }

    [Fact]
    public async Task Remittance_is_posted_citing_the_mother_note()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);
        await RemittanceOfAsync(s, MotherDocEntry);

        Assert.Equal(WithMotherReference(OrdinaryBody(s)), await ConfirmedBodyAsync(s));
    }

    [Fact]
    public async Task Document_without_role_keeps_the_body_with_the_feature_on()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);

        Assert.Equal(OrdinaryBody(s), await ConfirmedBodyAsync(s));
    }

    [Fact]
    public async Task Feature_off_ignores_the_stored_mother_role()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: false);
        await s.UpdateAsync(d => d.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother);

        Assert.Equal(OrdinaryBody(s), await ConfirmedBodyAsync(s));
    }

    [Theory]
    [InlineData(MotherDocEntry)]
    [InlineData(null)]
    public async Task Feature_off_ignores_the_stored_remittance_role(int? motherDocEntry)
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: false);
        await RemittanceOfAsync(s, motherDocEntry);

        Assert.Equal(OrdinaryBody(s), await ConfirmedBodyAsync(s));
    }

    [Fact]
    public async Task Mother_not_posted_refuses_the_remittance_without_calling_the_service_layer()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);
        await RemittanceOfAsync(s, motherDocEntry: null);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(Refusal, e.Message);
        AssertNoServiceLayerCall(s);
        Assert.Empty(await s.RequestsAsync());
        await s.AssertNothingPostedInSiagroAsync();
    }

    /// <summary>A sincronização devolve a Pendente a mãe cancelada no SAP; o DocEntry que sobrar não é citado.</summary>
    [Theory]
    [InlineData(InvoiceStatus.Pending)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task Mother_no_longer_confirmed_is_not_cited(InvoiceStatus motherStatus)
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);
        await RemittanceOfAsync(s, MotherDocEntry, motherStatus);

        var e = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal(Refusal, e.Message);
        AssertNoServiceLayerCall(s);
    }

    /// <summary>Chamado direto (sem o EnsureCanPostAsync), o lançamento também recusa antes de gravar no SAP.</summary>
    [Fact]
    public async Task Post_alone_refuses_before_writing_in_sap()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);
        await RemittanceOfAsync(s, motherDocEntry: null);
        var document = await s.LoadAsync();

        var e = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service().PostAsync(document, document.Items.ToList(), "tester"));

        Assert.Equal(Refusal, e.Message);
        AssertNoServiceLayerCall(s);
    }

    /// <summary>A recusa vem antes da troca do esboço que sobrou: nada é apagado nem criado no SAP.</summary>
    [Fact]
    public async Task Leftover_draft_is_not_deleted_when_the_mother_has_no_note()
    {
        var s = await CreateAsync();
        s.Clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await SwitchAsync(s, purchaseCoverage: true);
        await RemittanceOfAsync(s, MotherDocEntry);
        s.Sap.FailConvertWith = new SapResultUnknownException("O SAP não respondeu a tempo.");
        await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());
        s.Sap.FailConvertWith = null;
        s.Db.Context.ChangeTracker.Clear();
        var mother = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.InvoiceNumber == "DE000001");
        mother.SapDocEntry = null;
        await s.Db.SaveChangesAsync();
        s.Clock.Advance(SapSalesInvoiceDraftService.ConversionSettleTime + TimeSpan.FromMinutes(1));
        var document = await s.LoadAsync();

        var posted = await Assert.ThrowsAsync<DefaultException>(() =>
            s.Service().PostAsync(document, document.Items.ToList(), "tester"));
        var confirmed = await Assert.ThrowsAsync<DefaultException>(() => s.ConfirmAsync());

        Assert.Equal((Refusal, Refusal), (posted.Message, confirmed.Message));
        Assert.Empty(s.Sap.DeletedDrafts);
        Assert.Empty(s.Sap.ConvertedDrafts);
        Assert.Equal(1, s.Sap.CreateAttempts);
    }

    /// <summary>A nota que uma tentativa anterior já lançou é adotada: a regra é só de quem vai criar a nota.</summary>
    [Fact]
    public async Task Live_note_of_a_previous_attempt_is_adopted_even_if_the_mother_lost_its_note()
    {
        var s = await CreateAsync();
        await SwitchAsync(s, purchaseCoverage: true);
        await RemittanceOfAsync(s, MotherDocEntry);
        await Assert.ThrowsAsync<DefaultException>(() => TaxTestServices.PurchaseConfirm(s.Db, s.Erp,
            PurchaseNfeTestSeed.Partners(), erpDocument: s.Service(), confirmDb: new CounterNoteIssueHarness.FailingSaveUnitOfWork(s.Db))
            .ExecuteAsync(s.Key, "tester"));
        s.Db.Context.ChangeTracker.Clear();
        var mother = await s.Db.Context.PurchaseInvoices.SingleAsync(i => i.InvoiceNumber == "DE000001");
        mother.SapDocEntry = null;
        await s.Db.SaveChangesAsync();
        s.Db.Context.ChangeTracker.Clear();

        await s.ConfirmAsync();

        Assert.Equal(InvoiceStatus.Confirmed, (await s.LoadAsync()).InvoiceStatus);
        Assert.Single(s.Sap.CreatedDrafts);
    }

    [Fact]
    public async Task Ordinary_document_is_posted_with_exactly_this_body()
    {
        var s = await CreateAsync();

        Assert.Equal(OrdinaryBody(s), await ConfirmedBodyAsync(s));
    }
}
