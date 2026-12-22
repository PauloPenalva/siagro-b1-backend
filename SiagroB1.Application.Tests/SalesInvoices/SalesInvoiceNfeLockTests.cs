using SiagroB1.Application.Services.Nfe;
using SiagroB1.Commons.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SiagroB1.Application.Services;
using SiagroB1.Application.Services.SalesContracts;
using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Application.Services.SalesShipmentReleases;
using SiagroB1.Application.Services.ShipmentLoads;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// Travas do documento com NF-e (spec §9.4 + decisão P11 do plano). Em processamento nada muda; com
/// a NF-e autorizada, o que foi ao XML não muda (inclusive depois de estornar a confirmação), e o
/// cancelamento espera o cancelamento na SEFAZ (2b). Os campos da NF-e só a emissão escreve.
/// </summary>
public class SalesInvoiceNfeLockTests
{
    private static async Task<(UnitOfWork Db, SalesInvoice Invoice)> SeedAsync(
        NfeStatus nfe, InvoiceStatus status = InvoiceStatus.Pending)
    {
        var db = TestDb.CreateUnitOfWork();
        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C1", BranchCode = "01", InvoiceStatus = status, NfeStatus = nfe,
            InvoiceDate = new DateTime(2026, 10, 2), Comments = "antes",
            Items =
            [
                new SalesInvoiceItem { Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 2m },
            ],
        };
        db.Context.SalesInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return (db, invoice);
    }

    private static SalesInvoicesUpdateService HeaderUpdate(UnitOfWork db) =>
        new(db, new FakeBusinessPartnerService(names: new() { ["C1"] = "CLIENTE", ["C2"] = "OUTRO" }),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesUpdateService>.Instance);

    private static SalesInvoicesItemsUpdateService ItemUpdate(UnitOfWork db) =>
        new(db, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA" }),
            new ShipmentLoadsClosureHookService(db.Context, new ShipmentLoadsChangeLogService(db.Context)),
            TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db), PurchaseDischargeTestServices.Sync(db), NullLogger<SalesInvoicesUpdateService>.Instance);

    [Fact]
    public async Task Processing_document_header_cannot_be_edited()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Processing);
        invoice.Comments = "depois";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Contains("em processamento", ex.Message);
    }

    [Fact]
    public async Task Authorized_document_cannot_change_the_customer()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);
        invoice.CardCode = "C2";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Contains("autorizada", ex.Message);
    }

    [Fact]
    public async Task Authorized_document_cannot_change_the_volume()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);
        invoice.VolumeSpecies = "SACO";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Contains("autorizada", ex.Message);
    }

    [Fact]
    public async Task Authorized_document_can_change_internal_comments()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);
        invoice.Comments = "depois";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal("depois", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).Comments);
    }

    [Fact]
    public async Task Patch_cannot_write_the_issuance_fields()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None);
        invoice.NfeStatus = NfeStatus.Authorized;
        invoice.NfeProtocol = "123";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Null(saved.NfeProtocol);
    }

    [Fact]
    public async Task Patch_cannot_write_the_cancellation_fields()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);
        invoice.NfeCancellationProtocol = "999";
        invoice.NfeCancelledAt = DateTime.Now;
        invoice.NfeCancellationReason = "escrito pela API indevidamente";
        invoice.NfeCancellationError = "x";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Null(saved.NfeCancellationProtocol);
        Assert.Null(saved.NfeCancelledAt);
        Assert.Null(saved.NfeCancellationReason);
        Assert.Null(saved.NfeCancellationError);
    }

    /// <summary>Pelo serviço de criação: um corpo "Autorizada" passaria pela guarda da confirmação direta.</summary>
    [Fact]
    public async Task Create_ignores_issuance_fields_in_the_body()
    {
        var db = TestDb.CreateUnitOfWork();
        db.Context.Branchs.Add(new Branch { Code = "01", BranchName = "MATRIZ", StateCode = "SP" });
        await db.SaveChangesAsync();

        var partners = new FakeBusinessPartnerService(names: new() { ["C1"] = "CLIENTE" }, states: new() { ["C1"] = "SP" });
        var usages = new UsageService(db, NullLogger<UsageService>.Instance);
        await usages.CreateAsync(new UsageModel
        {
            Name = "Venda", CfopOutgoingInState = "5102", CfopOutgoingOutState = "6102",
            RequiresQuantity = true, IsDefault = true,
        });

        var invoice = new SalesInvoice
        {
            Key = Guid.NewGuid(), BranchCode = "01", CardCode = "C1", InvoiceDate = new DateTime(2026, 10, 2),
            NfeStatus = NfeStatus.Authorized, NfeProtocol = "123456", NfeRandomCode = "12345678",
            NfeConfirmationError = "x",
            Items =
            [
                new SalesInvoiceItem
                {
                    Key = Guid.NewGuid(), ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 10m, UnitPrice = 2m,
                    SalesContractKey = Guid.NewGuid(),
                },
            ],
        };

        await new SalesInvoicesCreateService(db, partners,
                new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA" }),
                new FakeDocNumberSequenceService(), new SalesInvoicesUsageGuardService(usages),
                new SalesInvoicesCfopResolveService(db, usages, partners), TaxTestServices.InactiveApply(db),
                TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesCreateService>.Instance)
            .ExecuteAsync(invoice, "tester");

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync(x => x.Key == invoice.Key);
        Assert.Equal(NfeStatus.None, saved.NfeStatus);
        Assert.Null(saved.NfeProtocol);
        Assert.Null(saved.NfeRandomCode);
        Assert.Null(saved.NfeConfirmationError);
    }

    /// <summary>Caminho vivo da Yokotobi e da MH Agro: o número/série/chave são digitados no formulário.</summary>
    [Fact]
    public async Task Document_without_nfe_keeps_the_tax_document_fields_writable()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None);
        invoice.TaxDocumentNumber = "000000010";
        invoice.TaxDocumentSeries = "1";
        invoice.ChaveNFe = "35261012345678000195550010000000101000000011";

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("000000010", saved.TaxDocumentNumber);
        Assert.Equal("1", saved.TaxDocumentSeries);
        Assert.Equal("35261012345678000195550010000000101000000011", saved.ChaveNFe);
    }

    [Fact]
    public async Task Emitted_document_keeps_the_tax_document_fields_unchanged()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);
        invoice.TaxDocumentNumber = "000000010";
        invoice.TaxDocumentSeries = "1";
        invoice.ChaveNFe = "CHAVE-ORIGINAL";
        await db.SaveChangesAsync();

        invoice.TaxDocumentNumber = "999";
        invoice.TaxDocumentSeries = "9";
        invoice.ChaveNFe = "CHAVE-FORJADA";
        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("000000010", saved.TaxDocumentNumber);
        Assert.Equal("1", saved.TaxDocumentSeries);
        Assert.Equal("CHAVE-ORIGINAL", saved.ChaveNFe);
    }

    [Fact]
    public async Task Authorized_line_cannot_change_quantity()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.Quantity = 20m;

        await Assert.ThrowsAsync<DefaultException>(() => ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester"));
    }

    [Fact]
    public async Task Authorized_line_accepts_the_delivery_reconciliation()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.DeliveredQuantity = 9m;

        await ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester");

        Assert.Equal(9m, (await db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync()).DeliveredQuantity);
    }

    [Fact]
    public async Task Line_cannot_be_added_to_an_authorized_document()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);

        await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesItemsCreateService(db, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA" }),
                    TaxTestServices.InactiveApply(db), TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesItemsCreateService>.Instance)
                .ExecuteAsync(new SalesInvoiceItem
                {
                    Key = Guid.NewGuid(), SalesInvoiceKey = invoice.Key, ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m,
                }, "tester"));
    }

    [Fact]
    public async Task Line_cannot_be_removed_while_processing()
    {
        var (db, _) = await SeedAsync(NfeStatus.Processing);
        var item = await db.Context.SalesInvoicesItems.AsNoTracking().SingleAsync();

        await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesItemsDeleteService(db, TaxTestServices.InactiveApply(db), NullLogger<SalesInvoicesItemsDeleteService>.Instance).ExecuteAsync(item.Key!.Value));
    }

    [Theory]
    [InlineData(NfeStatus.Processing)]
    [InlineData(NfeStatus.Authorized)]
    [InlineData(NfeStatus.Denied)]
    public async Task Document_with_nfe_cannot_be_deleted(NfeStatus nfe)
    {
        var (db, invoice) = await SeedAsync(nfe);

        await Assert.ThrowsAsync<DefaultException>(() => new SalesInvoicesDeleteService(db,
                new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
                NullLogger<SalesInvoicesDeleteService>.Instance)
            .ExecuteAsync(invoice.Key, "tester"));
    }

    [Fact]
    public async Task Rejected_document_can_be_deleted()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Rejected);
        db.Context.SalesInvoiceNfeXmls.Add(new SalesInvoiceNfeXml
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoice.Key, Kind = NfeXmlKind.Signed,
            Xml = "<NFe/>", CreatedAt = DateTime.Now,
        });
        await db.SaveChangesAsync();

        var deleted = await new SalesInvoicesDeleteService(db,
                new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
                NullLogger<SalesInvoicesDeleteService>.Instance)
            .ExecuteAsync(invoice.Key, "tester");

        Assert.True(deleted);
        Assert.False(await db.Context.SalesInvoiceNfeXmls.AnyAsync(x => x.SalesInvoiceKey == invoice.Key));
    }

    /// <summary>A remoção dos XMLs vem depois de todas as guardas: recusado o delete, nada fica marcado.</summary>
    [Fact]
    public async Task Refused_delete_does_not_leave_the_xmls_marked_for_removal()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Rejected);
        db.Context.SalesInvoiceNfeXmls.Add(new SalesInvoiceNfeXml
        {
            Key = Guid.NewGuid(), SalesInvoiceKey = invoice.Key, Kind = NfeXmlKind.Signed,
            Xml = "<NFe/>", CreatedAt = DateTime.Now,
        });
        db.Context.ShipmentLoadsDischargesItems.Add(new ShipmentLoadDischargeItem
        {
            Key = Guid.NewGuid(), DischargeKey = Guid.NewGuid(), SalesInvoiceKey = invoice.Key,
            SalesInvoiceItemKey = invoice.Items.Single().Key!.Value, Quantity = 1m,
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DefaultException>(() => new SalesInvoicesDeleteService(db,
                new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
                NullLogger<SalesInvoicesDeleteService>.Instance)
            .ExecuteAsync(invoice.Key, "tester"));

        Assert.DoesNotContain(db.Context.ChangeTracker.Entries<SalesInvoiceNfeXml>(), e => e.State == EntityState.Deleted);
    }

    [Fact]
    public async Task Document_with_authorized_nfe_cannot_be_cancelled()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => new SalesInvoicesCancelService(db,
                new SalesShipmentReleasesRecalculateShippedService(db.Context),
                new SalesContractsAllocationDeleteForInvoiceService(db),
                new ShipmentLoadsBalanceHookService(db.Context, new ShipmentLoadsMovementLogService(db.Context)),
                NullLogger<SalesInvoicesCancelService>.Instance)
            .ExecuteAsync(invoice.Key, "tester"));

        Assert.Contains("SEFAZ", ex.Message);
    }

    [Fact]
    public async Task Manual_tax_document_is_refused_after_issuance()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Rejected);

        await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesSetDocumentNumberService(db, new SalesInvoicesChangeLogService(db.Context))
                .ExecuteAsync(invoice.Key, "000000010", "1", null, "tester"));
    }

    /// <summary>Número reservado (cNF gravado) já é da emissão, mesmo com a situação ainda None.</summary>
    [Fact]
    public async Task Reserved_number_cannot_be_overwritten_by_a_patch()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None);
        invoice.NfeRandomCode = "12345678";
        invoice.TaxDocumentNumber = "000000007";
        invoice.TaxDocumentSeries = "1";
        await db.SaveChangesAsync();

        invoice.TaxDocumentNumber = "999";
        invoice.TaxDocumentSeries = "9";
        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        var saved = await db.Context.SalesInvoices.AsNoTracking().SingleAsync();
        Assert.Equal("000000007", saved.TaxDocumentNumber);
        Assert.Equal("1", saved.TaxDocumentSeries);
    }

    [Fact]
    public async Task Reserved_number_refuses_informar_nota_fiscal()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None);
        invoice.NfeRandomCode = "12345678";
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DefaultException>(() =>
            new SalesInvoicesSetDocumentNumberService(db, new SalesInvoicesChangeLogService(db.Context))
                .ExecuteAsync(invoice.Key, "000000010", "1", null, "tester"));
    }

    [Fact]
    public async Task Authorized_line_cannot_change_the_freight()
    {
        var (db, _) = await SeedAsync(NfeStatus.Authorized, InvoiceStatus.Confirmed);
        var item = await db.Context.SalesInvoicesItems.SingleAsync();
        item.FreightValue = 10m;

        var e = await Assert.ThrowsAsync<DefaultException>(() => ItemUpdate(db).ExecuteAsync(item.Key!.Value, item, "tester"));

        Assert.Equal("A NF-e deste documento já foi autorizada: os dados que foram para a nota não podem mudar.", e.Message);
    }

    [Fact]
    public async Task Cancelled_nfe_document_cannot_change_the_customer()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Cancelled);
        invoice.CardCode = "C2";

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Contains("cancelada", ex.Message);
    }

    [Fact]
    public void Cancelled_nfe_document_cannot_be_deleted()
    {
        var ex = Assert.Throws<DefaultException>(() =>
            SalesInvoiceNfeLock.EnsureDeletable(new SalesInvoice { CardCode = "C1", NfeStatus = NfeStatus.Cancelled }));

        Assert.Contains("cancelada", ex.Message);
    }

    [Fact]
    public void Lines_of_cancelled_nfe_document_cannot_change()
    {
        Assert.Throws<DefaultException>(() => SalesInvoiceNfeLock.EnsureLinesChangeable(NfeStatus.Cancelled));
    }

    [Theory]
    [InlineData(NfeStatus.Authorized, "justificativa")]
    [InlineData(NfeStatus.Cancelled, "Concluir cancelamento")]
    public void Common_cancel_of_emitted_nfe_points_to_the_right_path(NfeStatus status, string expected)
    {
        var ex = Assert.Throws<DefaultException>(() =>
            SalesInvoiceNfeLock.EnsureCancellable(new SalesInvoice { CardCode = "C1", NfeStatus = status }));

        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData(NfeStatus.Processing)]
    [InlineData(NfeStatus.Authorized)]
    [InlineData(NfeStatus.Cancelled)]
    public async Task Reverse_is_refused_for_emitted_nfe(NfeStatus status)
    {
        var (db, invoice) = await SeedAsync(status, InvoiceStatus.Confirmed);

        var ex = await Assert.ThrowsAsync<DefaultException>(() => new SalesInvoicesReverseConfirmService(
                db, null!, null!, null!, null!, new FakeStringLocalizer<Resource>())
            .ExecuteAsync(invoice.Key, "tester"));

        Assert.Equal(NfeLockRules.EmittedReverseMessage, ex.Message);
    }

    [Fact]
    public async Task Authorized_document_cannot_change_the_document_kind()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Authorized);
        invoice.TaxDocumentKind = TaxDocumentKind.Other;

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Contains("autorizada", ex.Message);
    }

    /// <summary>Rejeitada com número reservado: virar "Outro" deixaria o número da série sem nota.</summary>
    [Fact]
    public async Task Document_with_a_reserved_number_cannot_change_the_document_kind()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.Rejected);
        invoice.NfeRandomCode = "12345678";
        await db.SaveChangesAsync();
        invoice.TaxDocumentKind = TaxDocumentKind.Other;

        var ex = await Assert.ThrowsAsync<DefaultException>(() => HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester"));

        Assert.Equal("Este documento já tem número de NF-e reservado: o tipo de documento não pode mudar.", ex.Message);
    }

    [Fact]
    public async Task Document_never_issued_can_change_the_document_kind()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None);
        invoice.TaxDocumentKind = TaxDocumentKind.Other;

        await HeaderUpdate(db).ExecuteAsync(invoice.Key, invoice, "tester");

        Assert.Equal(TaxDocumentKind.Other,
            (await db.Context.SalesInvoices.AsNoTracking().SingleAsync(i => i.Key == invoice.Key)).TaxDocumentKind);
    }

    // --- GAC-1226 Parte B: em SAPB1 o confirmado só trava no documento de carga de filial vinculada ao SAP ---

    private static async Task<(UnitOfWork Db, SalesInvoice Invoice)> SeedSapb1ConfirmedAsync(bool onLoad)
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None, InvoiceStatus.Confirmed);
        db.Context.Branchs.Add(new Branch
        {
            Code = "01", BranchName = "MATRIZ", StateCode = "SP", TaxRegime = TaxRegime.Normal, IssuesNfe = true,
            SapNfSequenceCode = 44, SapWarehouseCode = "02",
        });
        invoice.ShipmentLoadKey = onLoad ? Guid.NewGuid() : null;
        await db.SaveChangesAsync();
        return (db, invoice);
    }

    private static SalesInvoicesUpdateService Sapb1HeaderUpdate(UnitOfWork db) =>
        new(db, new FakeBusinessPartnerService(names: new() { ["C1"] = "CLIENTE" }),
            TaxTestServices.Apply(db, new FakeBusinessPartnerService(), "SAPB1", withIssuanceGate: true),
            TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesUpdateService>.Instance);

    [Fact]
    public async Task Sapb1_confirmed_load_document_in_a_linked_branch_is_frozen()
    {
        var (db, invoice) = await SeedSapb1ConfirmedAsync(onLoad: true);
        var changed = new SalesInvoice
        {
            Key = invoice.Key, CardCode = "C1", BranchCode = "01", InvoiceStatus = InvoiceStatus.Confirmed,
            ShipmentLoadKey = invoice.ShipmentLoadKey, InvoiceDate = invoice.InvoiceDate, TaxPayerComments = "novo texto",
        };

        var e = await Assert.ThrowsAsync<DefaultException>(() => Sapb1HeaderUpdate(db).ExecuteAsync(invoice.Key, changed, "tester"));

        Assert.Equal(SalesInvoiceNfeLock.ConfirmedMessage, e.Message);
    }

    [Fact]
    public async Task Sapb1_confirmed_loose_document_stays_editable()
    {
        var (db, invoice) = await SeedSapb1ConfirmedAsync(onLoad: false);
        var changed = new SalesInvoice
        {
            Key = invoice.Key, CardCode = "C1", BranchCode = "01", InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceDate = invoice.InvoiceDate, TaxPayerComments = "novo texto",
        };

        await Sapb1HeaderUpdate(db).ExecuteAsync(invoice.Key, changed, "tester");

        Assert.Equal("novo texto", (await db.Context.SalesInvoices.AsNoTracking().SingleAsync()).TaxPayerComments);
    }

    // Em produção o portão de emissão é injetado: os testes acima de SAPB1/STANDALONE com o portão nulo só cobrem o fallback.

    [Fact]
    public async Task Standalone_confirmed_document_is_frozen_with_the_real_gate_injected()
    {
        var (db, invoice) = await SeedAsync(NfeStatus.None, InvoiceStatus.Confirmed);
        db.Context.Branchs.Add(new Branch
        {
            Code = "01", BranchName = "MATRIZ", StateCode = "SP", TaxRegime = TaxRegime.Normal, IssuesNfe = true,
        });
        await db.SaveChangesAsync();
        var changed = new SalesInvoice
        {
            Key = invoice.Key, CardCode = "C1", BranchCode = "01", InvoiceStatus = InvoiceStatus.Confirmed,
            InvoiceDate = invoice.InvoiceDate, TaxPayerComments = "novo texto",
        };
        var service = new SalesInvoicesUpdateService(db, new FakeBusinessPartnerService(names: new() { ["C1"] = "CLIENTE" }),
            TaxTestServices.Apply(db, new FakeBusinessPartnerService(), "STANDALONE", withIssuanceGate: true),
            TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesUpdateService>.Instance);

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(invoice.Key, changed, "tester"));

        Assert.Equal(SalesInvoiceNfeLock.ConfirmedMessage, e.Message);
    }

    [Fact]
    public async Task Sapb1_confirmed_load_document_refuses_a_new_line()
    {
        var (db, invoice) = await SeedSapb1ConfirmedAsync(onLoad: true);
        var service = new SalesInvoicesItemsCreateService(db, new FakeItemService(new Dictionary<string, string> { ["SOJA"] = "SOJA" }),
            TaxTestServices.Apply(db, new FakeBusinessPartnerService(), "SAPB1", withIssuanceGate: true),
            TaxTestServices.InactiveFiscalComplement(db), NullLogger<SalesInvoicesItemsCreateService>.Instance);

        var e = await Assert.ThrowsAsync<DefaultException>(() => service.ExecuteAsync(
            new SalesInvoiceItem
            {
                Key = Guid.NewGuid(), SalesInvoiceKey = invoice.Key, ItemCode = "SOJA", UnitOfMeasureCode = "KG", Quantity = 1m, UnitPrice = 1m,
            }, "tester"));

        Assert.Equal(SalesInvoiceNfeLock.ConfirmedMessage, e.Message);
    }

    /// <summary>GAC-1226 parte A: o documento só fiscal confirmado congela como o Normal; a devolução fiscal pede a marca.</summary>
    [Theory]
    [InlineData(SalesInvoiceType.Normal, false, true)]
    [InlineData(SalesInvoiceType.Complement, false, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, true, true)]
    [InlineData(SalesInvoiceType.FiscalReturn, false, false)]
    [InlineData(SalesInvoiceType.Return, true, true)]
    [InlineData(SalesInvoiceType.Return, false, false)]
    public void Confirmed_document_is_frozen_by_type(SalesInvoiceType type, bool nfeReturn, bool expected)
    {
        Assert.Equal(expected, SalesInvoiceNfeLock.IsConfirmedFrozen(InvoiceStatus.Confirmed, type, true, nfeReturn));
        Assert.False(SalesInvoiceNfeLock.IsConfirmedFrozen(InvoiceStatus.Confirmed, type, false, nfeReturn));
        Assert.False(SalesInvoiceNfeLock.IsConfirmedFrozen(InvoiceStatus.Pending, type, true, nfeReturn));
    }
}
