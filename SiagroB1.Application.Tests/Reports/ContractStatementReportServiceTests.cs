using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;
using SiagroB1.Reports.Dtos;
using SiagroB1.Reports.Services;
using static SiagroB1.Application.Tests.Support.ContractPositionSeed;

namespace SiagroB1.Application.Tests.Reports;

public class ContractStatementReportServiceTests
{
    private static IConfiguration Config(string erp = "STANDALONE") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Erp"] = erp }).Build();

    private static ContractStatementReportService Service(IUnitOfWork db, IFastReportService? report = null, string erp = "STANDALONE") =>
        new(db, report ?? new RecordingFastReportService(), Config(erp));

    private static StorageTransaction Ticket(string code, StorageTransactionType type, decimal gross, decimal net, DateTime date) => new()
    {
        Key = Guid.NewGuid(), Code = code, TransactionType = type, TransactionDate = date,
        CardCode = "F001", ItemCode = "10001", UnitOfMeasureCode = "KG", WarehouseCode = "ARM01",
        GrossWeight = gross, DryingDiscount = gross - net, NetWeight = net, TruckCode = "ABC1D23",
        InvoiceNumber = "123", InvoiceSerie = "1",
    };

    private static PurchaseInvoice PurchaseNf(string number, PurchaseInvoiceType type, DateTime date,
        InvoiceStatus status = InvoiceStatus.Confirmed) => new()
    {
        Key = Guid.NewGuid(), CardCode = "F001", InvoiceType = type, InvoiceStatus = status,
        TaxDocumentNumber = number, TaxDocumentSeries = "1", IssueDate = date,
    };

    private static PurchaseInvoiceItem PurchaseNfItem(PurchaseInvoice nf, PurchaseContract c, decimal qty, decimal price,
        decimal complement = 0m, decimal icms = 0m) => new()
    {
        Key = Guid.NewGuid(), PurchaseInvoiceKey = nf.Key, PurchaseContractKey = c.Key, ItemCode = "10001",
        Quantity = qty, UnitPrice = price, ComplementAmount = complement, IcmsValue = icms, Cfop = "1102",
    };

    private static FinancialDocument Title(string code, FinancialDocumentNature nature, decimal net, decimal settled = 0m,
        FinancialDirection direction = FinancialDirection.Payable, Guid? purchaseKey = null, Guid? salesKey = null,
        FinancialDocumentStatus status = FinancialDocumentStatus.Open, decimal applied = 0m,
        FinancialDocumentOrigin origin = FinancialDocumentOrigin.PurchaseFiscalReconciliation) => new()
    {
        Key = Guid.NewGuid(), Code = code, Nature = nature, NetAmount = net, SettledAmount = settled, AppliedAmount = applied,
        Direction = direction, PurchaseContractKey = purchaseKey, SalesContractKey = salesKey, Status = status,
        CardCode = "F001", DueDate = new DateTime(2026, 9, 30), OriginType = origin,
    };

    [Fact]
    public async Task Purchase_lists_physical_fiscal_and_financial_with_signs()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase(total: 1_000m, price: 2m);
        var t1 = Ticket("R1", StorageTransactionType.Purchase, 620m, 600m, new DateTime(2026, 8, 1));
        var t2 = Ticket("R2", StorageTransactionType.PurchaseReturn, 50m, 50m, new DateTime(2026, 8, 5));
        db.Context.PurchaseContracts.Add(c);
        db.Context.StorageTransactions.AddRange(t1, t2);
        db.Context.PurchaseContractsAllocations.AddRange(
            new PurchaseContractAllocation { Key = Guid.NewGuid(), PurchaseContractKey = c.Key, StorageTransactionKey = t1.Key, Volume = 600m },
            new PurchaseContractAllocation { Key = Guid.NewGuid(), PurchaseContractKey = c.Key, StorageTransactionKey = t2.Key, Volume = -50m });
        db.Context.PurchaseContractsWashouts.Add(Washout(c, 1, 100m));

        var normal = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        var ret = PurchaseNf("11", PurchaseInvoiceType.Return, new DateTime(2026, 8, 6));
        var compl = PurchaseNf("12", PurchaseInvoiceType.ValueComplement, new DateTime(2026, 8, 7));
        var cancelled = PurchaseNf("13", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 8), InvoiceStatus.Cancelled);
        db.Context.PurchaseInvoices.AddRange(normal, ret, compl, cancelled);
        db.Context.PurchaseInvoicesItems.AddRange(
            PurchaseNfItem(normal, c, 600m, 2m, icms: 10m),
            PurchaseNfItem(ret, c, 50m, 2m),
            PurchaseNfItem(compl, c, 0m, 0m, complement: 30m),
            PurchaseNfItem(cancelled, c, 999m, 2m));

        var firm = Title("T1", FinancialDocumentNature.Firm, 1_200m, settled: 500m, purchaseKey: c.Key);
        var back = Title("T2", FinancialDocumentNature.PurchaseReturn, 100m, direction: FinancialDirection.Receivable, purchaseKey: c.Key);
        var advance = Title("T3", FinancialDocumentNature.Advance, 300m, settled: 300m, applied: 200m, purchaseKey: c.Key,
            origin: FinancialDocumentOrigin.Manual);
        var provisional = Title("T4", FinancialDocumentNature.Provisional, 2_000m, purchaseKey: c.Key,
            origin: FinancialDocumentOrigin.PurchaseContractPriceFixation);
        var canceled = Title("T5", FinancialDocumentNature.Firm, 9_999m, purchaseKey: c.Key, status: FinancialDocumentStatus.Canceled);
        db.Context.FinancialDocuments.AddRange(firm, back, advance, provisional, canceled);
        db.Context.FinancialSettlements.AddRange(
            new FinancialSettlement { Key = Guid.NewGuid(), FinancialDocumentKey = firm.Key, Amount = 500m, SettlementDate = new DateTime(2026, 9, 1) },
            new FinancialSettlement { Key = Guid.NewGuid(), FinancialDocumentKey = provisional.Key, Amount = 1m, SettlementDate = new DateTime(2026, 9, 1) });
        await db.Context.SaveChangesAsync();

        var data = await Service(db).PurchaseAsync(c.Key);

        var physical = data.Rows.Where(r => r.Section == ContractStatementReportService.PhysicalSection).ToList();
        Assert.Equal(new[] { ("R1", "Compra", 600m), ("R2", "Devolução", -50m), ("Washout 1", "Washout", 100m) },
            physical.Select(r => (r.Document, r.Movement, r.Q4)).ToArray());
        Assert.Equal((620m, 20m, 600m), (physical[0].Q1, physical[0].Q2, physical[0].Q3));

        var fiscal = data.Rows.Where(r => r.Section == ContractStatementReportService.FiscalSection).ToList();
        Assert.Equal(new[] { ("10/1", 600m, 1_200m), ("11/1", -50m, -100m), ("12/1", 0m, 30m) },
            fiscal.Select(r => (r.Document, r.Q1, r.A1)).ToArray());
        Assert.Equal(10m, fiscal[0].A2);

        var titles = data.Rows.Where(r => r.Section == ContractStatementReportService.TitlesSection).ToList();
        Assert.Equal(new[] { ("T1", 1_200m, 700m), ("T2", -100m, -100m), ("T3", 300m, 0m) },
            titles.Select(r => (r.Document, r.A1, r.A3)).ToArray());

        var settlements = data.Rows.Where(r => r.Section == ContractStatementReportService.SettlementsSection).ToList();
        Assert.Equal(new[] { ("T1", 500m) }, settlements.Select(r => (r.Document, r.A1)).ToArray());

        // Seções em ordem e nenhuma fixação em contrato de preço fixo.
        Assert.Equal(data.Rows.Select(r => r.Section).Order(), data.Rows.Select(r => r.Section));
        Assert.DoesNotContain(data.Rows, r => r.Section == ContractStatementReportService.FixationsSection);

        Assert.Contains("Saldo físico", data.Summary);
        Assert.Contains("350,000 KG", data.Summary);          // 1000 − 550 − 100
        Assert.Contains("1.130,00", data.Summary);            // valor fiscal líquido
        Assert.Contains("Diferença fiscal × financeiro ", data.Summary);
        Assert.Matches(@"Diferença fiscal × financeiro \.*: +30,00", data.Summary); // 1130 − (1200 − 100)
        Assert.Matches(@"Adiantamento não compensado \.*: +100,00", data.Summary);
        Assert.Matches(@"Saldo a pagar \.*: +500,00", data.Summary);               // (700 − 100) − 100
        Assert.Matches(@"Saldo provisório a faturar \.*: +2\.000,00", data.Summary);
        Assert.Contains("Contrato: PC000001", data.Header);
    }

    [Fact]
    public async Task Sales_shows_destination_weight_and_breakage_only_on_closed_owner_line()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Sales(total: 1_000m, price: 3m, type: ContractType.ToBeDetermined);
        var nf = new SalesInvoice
        {
            Key = Guid.NewGuid(), CardCode = "C001", InvoiceDate = new DateTime(2026, 8, 10), InvoiceStatus = InvoiceStatus.Confirmed,
            TaxDocumentNumber = "77", TaxDocumentSeries = "1", TruckCode = "XYZ9A99",
        };
        var closedItem = SalesItem(100m, closed: true, delivered: 92m, loss: 2.5m);
        closedItem.SalesInvoiceKey = nf.Key;
        closedItem.SalesContractKey = c.Key;
        closedItem.UnitPrice = 3m;
        db.Context.SalesContracts.Add(c);
        db.Context.SalesInvoices.Add(nf);
        db.Context.SalesInvoicesItems.Add(closedItem);
        db.Context.SalesContractsAllocations.Add(SalesAllocation(c, closedItem, 100m));
        db.Context.SalesContractsPriceFixations.Add(new SalesContractPriceFixation
        {
            Key = Guid.NewGuid(), SalesContractKey = c.Key, FixationVolume = 400m, FixationPrice = 3m,
            Status = PriceFixationStatus.Confirmed, FixationDate = new DateTime(2026, 8, 1),
        });
        db.Context.FinancialDocuments.Add(Title("R1", FinancialDocumentNature.Firm, 300m, direction: FinancialDirection.Receivable,
            salesKey: c.Key, origin: FinancialDocumentOrigin.SalesInvoice));
        await db.Context.SaveChangesAsync();

        var data = await Service(db).SalesAsync(c.Key);

        var physical = Assert.Single(data.Rows, r => r.Section == ContractStatementReportService.PhysicalSection);
        Assert.Equal(("77/1", "Faturamento", "XYZ9A99", 100m, 92m, -10.5m, 100m),
            (physical.Document, physical.Movement, physical.Detail1, physical.Q1, physical.Q2, physical.Q3, physical.Q4));

        var fixation = Assert.Single(data.Rows, r => r.Section == ContractStatementReportService.FixationsSection);
        Assert.Equal(1_200m, fixation.A1);

        Assert.Matches(@"Entregue \.*: +89,500 KG", data.Summary);
        Assert.Matches(@"Valor contratado \.*: +1\.200,00", data.Summary);
        Assert.Matches(@"Diferença fiscal × financeiro \.*: +0,00", data.Summary);
        Assert.Matches(@"Saldo a receber \.*: +300,00", data.Summary);
    }

    [Fact]
    public async Task Renders_a_pdf_with_every_section()
    {
        global::FastReport.Utils.RegisteredObjects.AddConnection(typeof(global::FastReport.Data.MsSqlDataConnection));
        global::FastReport.Utils.Config.WebMode = true;
        var contentRoot = Path.Combine(Path.GetTempPath(), "siagro-contract-statement-pdf", Guid.NewGuid().ToString("N"));
        try
        {
            var templates = Path.Combine(contentRoot, "Reports", "Templates");
            Directory.CreateDirectory(templates);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "ReportTemplates", "ContractStatement.frx"),
                Path.Combine(templates, "ContractStatement.frx"));
            var images = Path.Combine(contentRoot, "wwwroot", "images");
            Directory.CreateDirectory(images);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "ReportsContentRoot", "wwwroot", "images", "logo.png"),
                Path.Combine(images, "logo.png"));

            var env = new TestWebHostEnvironment(contentRoot);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Erp"] = "STANDALONE", ["CompanyName"] = "ACME AGRO LTDA", ["CompanyLogoPath"] = "wwwroot/images/logo.png",
            }).Build();
            var fastReport = new FastReportService(env, configuration,
                new ReportHeaderService(env, configuration, new TestLogger<ReportHeaderService>(), FakeCompanyContext.Unresolved()),
                FakeCompanyContext.Unresolved());

            var db = TestDb.CreateUnitOfWork();
            var c = Purchase(total: 1_000m, price: 2m, type: ContractType.ToBeDetermined);
            var t1 = Ticket("R1", StorageTransactionType.Purchase, 620m, 600m, new DateTime(2026, 8, 1));
            var nf = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
            var firm = Title("T1", FinancialDocumentNature.Firm, 1_200m, settled: 500m, purchaseKey: c.Key);
            db.Context.PurchaseContracts.Add(c);
            db.Context.StorageTransactions.Add(t1);
            db.Context.PurchaseContractsAllocations.Add(new PurchaseContractAllocation
                { Key = Guid.NewGuid(), PurchaseContractKey = c.Key, StorageTransactionKey = t1.Key, Volume = 600m });
            db.Context.PurchaseInvoices.Add(nf);
            db.Context.PurchaseInvoicesItems.Add(PurchaseNfItem(nf, c, 600m, 2m, icms: 10m));
            db.Context.PurchaseContractsPriceFixations.Add(new PurchaseContractPriceFixation
            {
                Key = Guid.NewGuid(), PurchaseContractKey = c.Key, FixationVolume = 600m, FixationPrice = 2m,
                Status = PriceFixationStatus.Confirmed, FixationDate = new DateTime(2026, 7, 20),
            });
            db.Context.FinancialDocuments.Add(firm);
            db.Context.FinancialSettlements.Add(new FinancialSettlement
                { Key = Guid.NewGuid(), FinancialDocumentKey = firm.Key, Amount = 500m, SettlementDate = new DateTime(2026, 9, 1) });
            await db.Context.SaveChangesAsync();

            var pdf = await new ContractStatementReportService(db, fastReport, configuration)
                .ExecuteAsync(ContractStatementSide.Purchase, c.Key);

            Assert.True(pdf.Length > 1000);
            Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
            ReportSample.WriteIfRequested("siagro-contract-statement", "ContractStatement.pdf", pdf);
        }
        finally
        {
            if (Directory.Exists(contentRoot))
                Directory.Delete(contentRoot, recursive: true);
        }
    }

    /// <summary>
    /// Entrega futura (GAC-1226 parte B): a NF mãe fatura a mercadoria e gera o título; a remessa só aparece na lista, sem
    /// quantidade nem valor, para o total da seção (somado pelo template) bater com o quadro.
    /// </summary>
    [Fact]
    public async Task Remittance_is_listed_but_only_the_mother_counts_as_billed()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase(total: 100_000m, price: 2m);
        var mother = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        mother.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        var remittance = PurchaseNf("11", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 6));
        remittance.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
        db.Context.PurchaseContracts.Add(c);
        db.Context.PurchaseInvoices.AddRange(mother, remittance);
        db.Context.PurchaseInvoicesItems.AddRange(
            PurchaseNfItem(mother, c, 100_000m, 2m), PurchaseNfItem(remittance, c, 60_000m, 2m, icms: 7m));
        db.Context.FinancialDocuments.Add(Title("T1", FinancialDocumentNature.Firm, 200_000m, purchaseKey: c.Key));
        await db.Context.SaveChangesAsync();

        var data = await Service(db).PurchaseAsync(c.Key);

        Assert.Equal(new[] { ("10/1", "Normal", 100_000m, 2m, 200_000m, 0m), ("11/1", "Remessa", 0m, 0m, 0m, 7m) },
            data.Rows.Where(r => r.Section == ContractStatementReportService.FiscalSection)
                .Select(r => (r.Document, r.Movement, r.Q1, r.Price, r.A1, r.A2)).ToArray());
        Assert.Matches(@"Quantidade faturada \(líquida de devoluções\) \.*: +100\.000,000 KG", data.Summary);
        Assert.Matches(@"Valor fiscal \(líquido\) \.*: +200\.000,00", data.Summary);
        Assert.Matches(@"Diferença fiscal × financeiro \.*: +0,00", data.Summary);
    }

    // ---------- nota que cobre o contrato por vínculo de cobertura (GAC-1226) ----------

    private static PurchaseInvoiceItem NoContract(PurchaseInvoice nf, decimal qty, decimal price)
    {
        var item = PurchaseNfItem(nf, Purchase(), qty, price);
        item.PurchaseContractKey = null;
        return item;
    }

    private static FiscalCoverageLink Link(PurchaseInvoiceItem line, PurchaseContract c, decimal kg, decimal amount,
        FiscalCoverageKind kind = FiscalCoverageKind.Invoice, FiscalCoverageStatus status = FiscalCoverageStatus.Active) => new()
    {
        Key = Guid.NewGuid(), Side = FiscalCoverageSide.Purchase, PurchaseInvoiceItemKey = line.Key, PurchaseContractKey = c.Key,
        Quantity = kg, Amount = amount, Kind = kind, Status = status, CreatedBy = "tester",
    };

    private static async Task<(string Document, string Movement, decimal Q, decimal Price, decimal Amount)[]> FiscalRowsAsync(
        IUnitOfWork db, PurchaseContract c)
    {
        db.Context.ChangeTracker.Clear();
        return (await Service(db).PurchaseAsync(c.Key)).Rows
            .Where(r => r.Section == ContractStatementReportService.FiscalSection)
            .Select(r => (r.Document, r.Movement, r.Q1, r.Price, r.A1)).ToArray();
    }

    [Fact]
    public async Task Mother_and_remittance_linked_only_by_coverage_are_listed_and_only_the_mother_counts()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase(total: 100_000m, price: 2.1m);
        var mother = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        mother.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        var remittance = PurchaseNf("11", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 6));
        remittance.FutureDeliveryRole = PurchaseFutureDeliveryRole.Remittance;
        var (motherLine, remittanceLine) = (NoContract(mother, 100_000m, 2.1m), NoContract(remittance, 40_000m, 2.1m));
        db.Context.PurchaseContracts.Add(c);
        db.Context.PurchaseInvoices.AddRange(mother, remittance);
        db.Context.PurchaseInvoicesItems.AddRange(motherLine, remittanceLine);
        db.Context.FiscalCoverageLinks.AddRange(
            Link(motherLine, c, 100_000m, 210_000m, FiscalCoverageKind.FutureDeliveryInvoice),
            Link(remittanceLine, c, 40_000m, 84_000m));
        db.Context.FinancialDocuments.Add(Title("T1", FinancialDocumentNature.Firm, 210_000m, purchaseKey: c.Key));
        await db.Context.SaveChangesAsync();

        Assert.Equal(new[] { ("10/1", "Normal", 100_000m, 2.1m, 210_000m), ("11/1", "Remessa", 0m, 0m, 0m) }, await FiscalRowsAsync(db, c));

        var summary = (await Service(db).PurchaseAsync(c.Key)).Summary;
        Assert.Matches(@"Quantidade faturada \(líquida de devoluções\) \.*: +100\.000,000 KG", summary);
        Assert.Matches(@"Valor fiscal \(líquido\) \.*: +210\.000,00", summary);
        Assert.Matches(@"Diferença fiscal × financeiro \.*: +0,00", summary);
    }

    [Fact]
    public async Task Ordinary_line_split_between_contracts_counts_the_linked_part_in_each()
    {
        var db = TestDb.CreateUnitOfWork();
        var (c1, c2) = (Purchase(), Purchase());
        c2.Code = "PC000002";
        var nf = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        var line = NoContract(nf, 1_000m, 2m);
        db.Context.PurchaseContracts.AddRange(c1, c2);
        db.Context.PurchaseInvoices.Add(nf);
        db.Context.PurchaseInvoicesItems.Add(line);
        // Dois vínculos no mesmo contrato (duas entregas) são uma linha só do extrato.
        db.Context.FiscalCoverageLinks.AddRange(Link(line, c1, 300m, 600m), Link(line, c1, 100m, 200m), Link(line, c2, 500m, 1_000m));
        await db.Context.SaveChangesAsync();

        Assert.Equal(new[] { ("10/1", "Normal", 400m, 2m, 800m) }, await FiscalRowsAsync(db, c1));
        Assert.Equal(new[] { ("10/1", "Normal", 500m, 2m, 1_000m) }, await FiscalRowsAsync(db, c2));
    }

    [Fact]
    public async Task Line_with_the_contract_and_a_link_to_it_counts_once()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase();
        var nf = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        var line = PurchaseNfItem(nf, c, 1_000m, 2m);
        db.Context.PurchaseContracts.Add(c);
        db.Context.PurchaseInvoices.Add(nf);
        db.Context.PurchaseInvoicesItems.Add(line);
        db.Context.FiscalCoverageLinks.Add(Link(line, c, 400m, 800m));
        await db.Context.SaveChangesAsync();

        Assert.Equal(new[] { ("10/1", "Normal", 1_000m, 2m, 2_000m) }, await FiscalRowsAsync(db, c));
    }

    /// <summary>O contrato que vale é o do vínculo: a parte vinculada a outro contrato sai do contrato da linha.</summary>
    [Theory]
    [InlineData("KG", 1_000, 2)]
    [InlineData("SC", 100, 20)]
    public async Task Part_linked_to_another_contract_leaves_the_contract_of_the_line(string unit, int quantity, int price)
    {
        var db = TestDb.CreateUnitOfWork();
        var (c, partial, rest) = (Purchase(), Purchase(), Purchase());
        (partial.Code, rest.Code) = ("PC000002", "PC000003");
        var nf = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        var line = PurchaseNfItem(nf, c, quantity, price);
        line.UnitOfMeasureCode = unit;
        db.Context.PurchaseContracts.AddRange(c, partial, rest);
        db.Context.PurchaseInvoices.Add(nf);
        db.Context.PurchaseInvoicesItems.Add(line);
        db.Context.FiscalCoverageLinks.Add(Link(line, partial, 400m, 800m));
        await db.Context.SaveChangesAsync();

        Assert.Equal(new[] { ("10/1", "Normal", quantity * 0.6m, (decimal)price, 1_200m) }, await FiscalRowsAsync(db, c));
        // A mesma unidade nos dois contratos: 400 kg são 40 SC da linha.
        Assert.Equal(new[] { ("10/1", "Normal", quantity * 0.4m, (decimal)price, 800m) }, await FiscalRowsAsync(db, partial));

        db.Context.FiscalCoverageLinks.Add(Link(line, rest, 600m, 1_200m));
        await db.Context.SaveChangesAsync();
        Assert.Empty(await FiscalRowsAsync(db, c));
    }

    /// <summary>O vínculo é em kg; o extrato sai na unidade da linha e do contrato, como as demais notas dele.</summary>
    [Fact]
    public async Task Mother_in_another_unit_linked_by_coverage_keeps_the_unit_of_the_line()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase(total: 1_000m, price: 126m);
        c.UnitOfMeasureCode = "SC";
        var mother = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        mother.FutureDeliveryRole = PurchaseFutureDeliveryRole.Mother;
        var line = NoContract(mother, 1_000m, 126m);
        line.UnitOfMeasureCode = "SC";
        db.Context.PurchaseContracts.Add(c);
        db.Context.PurchaseInvoices.Add(mother);
        db.Context.PurchaseInvoicesItems.Add(line);
        db.Context.FiscalCoverageLinks.Add(Link(line, c, 60_000m, 126_000m, FiscalCoverageKind.FutureDeliveryInvoice));
        await db.Context.SaveChangesAsync();

        Assert.Equal(new[] { ("10/1", "Normal", 1_000m, 126m, 126_000m) }, await FiscalRowsAsync(db, c));
        Assert.Matches(@"Quantidade faturada \(líquida de devoluções\) \.*: +1\.000,000 SC", (await Service(db).PurchaseAsync(c.Key)).Summary);
    }

    // ---------- NF do produtor e contranota: a mesma compra em dois documentos ----------

    /// <summary>NF do produtor "10" e contranota "20" de 1.000 kg a R$ 2,00; os contratos são os das linhas.</summary>
    private static async Task<(IUnitOfWork Db, PurchaseContract X, PurchaseContract Y, PurchaseInvoiceItem CounterNote)> PairAsync(
        bool counterNoteWithContract, InvoiceStatus counterNoteStatus = InvoiceStatus.Confirmed)
    {
        var db = TestDb.CreateUnitOfWork();
        var (x, y) = (Purchase(), Purchase());
        y.Code = "PC000002";
        var producer = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        var note = PurchaseNf("20", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 3), counterNoteStatus);
        note.ProducerInvoiceKey = producer.Key;
        var bought = PurchaseNfItem(producer, x, 1_000m, 2m);
        var line = counterNoteWithContract ? PurchaseNfItem(note, x, 1_000m, 2m) : NoContract(note, 1_000m, 2m);
        line.ProducerInvoiceItemKey = bought.Key;
        db.Context.PurchaseContracts.AddRange(x, y);
        db.Context.PurchaseInvoices.AddRange(producer, note);
        db.Context.PurchaseInvoicesItems.AddRange(bought, line);
        await db.Context.SaveChangesAsync();
        return (db, x, y, line);
    }

    private static async Task LinkAsync(IUnitOfWork db, FiscalCoverageLink link)
    {
        db.Context.FiscalCoverageLinks.Add(link);
        await db.Context.SaveChangesAsync();
    }

    [Fact]
    public async Task Producer_note_leaves_with_the_counter_note_linked_to_another_contract()
    {
        var (db, x, y, note) = await PairAsync(counterNoteWithContract: true);
        Assert.Equal(new[] { ("20/1", "Normal", 1_000m, 2m, 2_000m) }, await FiscalRowsAsync(db, x));

        await LinkAsync(db, Link(note, y, 1_000m, 2_000m));

        Assert.Empty(await FiscalRowsAsync(db, x));
        Assert.Equal(new[] { ("20/1", "Normal", 1_000m, 2m, 2_000m) }, await FiscalRowsAsync(db, y));
    }

    /// <summary>Contranota sem contrato na linha: conta a parte vinculada, e só o que falta vincular fica na NF do produtor.</summary>
    [Fact]
    public async Task Producer_note_counts_only_what_the_counter_note_without_contract_does_not_cover()
    {
        var (db, x, y, note) = await PairAsync(counterNoteWithContract: false);
        Assert.Equal(new[] { ("10/1", "Normal", 1_000m, 2m, 2_000m) }, await FiscalRowsAsync(db, x));

        await LinkAsync(db, Link(note, x, 400m, 800m));
        Assert.Equal(new[] { ("10/1", "Normal", 600m, 2m, 1_200m), ("20/1", "Normal", 400m, 2m, 800m) }, await FiscalRowsAsync(db, x));

        await LinkAsync(db, Link(note, y, 100m, 200m));
        Assert.Equal(new[] { ("10/1", "Normal", 500m, 2m, 1_000m), ("20/1", "Normal", 400m, 2m, 800m) }, await FiscalRowsAsync(db, x));

        await LinkAsync(db, Link(note, x, 500m, 1_000m));
        Assert.Equal(new[] { ("20/1", "Normal", 900m, 2m, 1_800m) }, await FiscalRowsAsync(db, x));
        Assert.Equal(new[] { ("20/1", "Normal", 100m, 2m, 200m) }, await FiscalRowsAsync(db, y));
    }

    /// <summary>Só a contranota confirmada substitui a NF do produtor; a pendente não soma com ela.</summary>
    [Theory]
    [InlineData(InvoiceStatus.Cancelled)]
    [InlineData(InvoiceStatus.Pending)]
    public async Task Producer_note_still_counts_when_the_counter_note_is_not_confirmed(InvoiceStatus status)
    {
        var (db, x, _, _) = await PairAsync(counterNoteWithContract: true, status);

        Assert.Equal(new[] { ("10/1", "Normal", 1_000m, 2m, 2_000m) }, await FiscalRowsAsync(db, x));
    }

    [Theory]
    [InlineData(FiscalCoverageStatus.Reversed)]
    [InlineData(FiscalCoverageStatus.Pending)]
    public async Task Link_that_is_not_active_never_counts(FiscalCoverageStatus status)
    {
        var db = TestDb.CreateUnitOfWork();
        var (c, other) = (Purchase(), Purchase());
        other.Code = "PC000002";
        var nf = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        var (loose, own) = (NoContract(nf, 1_000m, 2m), PurchaseNfItem(nf, other, 500m, 2m));
        db.Context.PurchaseContracts.AddRange(c, other);
        db.Context.PurchaseInvoices.Add(nf);
        db.Context.PurchaseInvoicesItems.AddRange(loose, own);
        db.Context.FiscalCoverageLinks.AddRange(
            Link(loose, c, 1_000m, 2_000m, status: status),
            Link(loose, c, 1_000m, 2_000m, FiscalCoverageKind.FutureDeliveryInvoice, status),
            Link(own, c, 500m, 1_000m, status: status));
        await db.Context.SaveChangesAsync();

        Assert.Empty(await FiscalRowsAsync(db, c));
        Assert.Equal(new[] { ("10/1", "Normal", 500m, 2m, 1_000m) }, await FiscalRowsAsync(db, other));
    }

    /// <summary>O vínculo da devolução de compra guarda kg e R$ positivos: quem dá o sinal é o tipo do documento.</summary>
    [Fact]
    public async Task Linked_return_is_negative()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase();
        var nf = PurchaseNf("10", PurchaseInvoiceType.Return, new DateTime(2026, 8, 2));
        var line = NoContract(nf, 100m, 2m);
        db.Context.PurchaseContracts.Add(c);
        db.Context.PurchaseInvoices.Add(nf);
        db.Context.PurchaseInvoicesItems.Add(line);
        db.Context.FiscalCoverageLinks.Add(Link(line, c, 100m, 200m));
        await db.Context.SaveChangesAsync();

        Assert.Equal(new[] { ("10/1", "Devolução", -100m, 2m, -200m) }, await FiscalRowsAsync(db, c));
    }

    // O GroupHeader ordena por Section por padrão, e essa ordenação não é estável: embaralhava as
    // datas dentro da seção. O serviço já entrega as linhas na ordem.
    [Fact]
    public void Template_keeps_the_service_row_order()
    {
        using var report = new global::FastReport.Report();
        report.Load(Path.Combine(AppContext.BaseDirectory, "ReportTemplates", "ContractStatement.frx"));
        var group = (global::FastReport.GroupHeaderBand)report.FindObject("GroupHeader1");
        Assert.Equal(global::FastReport.SortOrder.None, group.SortOrder);
    }

    [Theory]
    [InlineData(FreightTerms.Cif, "CIF")]
    [InlineData(FreightTerms.None, "Sem frete")]
    public void Freight_is_translated(FreightTerms terms, string expected) =>
        Assert.Equal(expected, ContractStatementReportService.FreightText(terms));

    /// <summary>
    /// GAC-1214: a devolução (romaneio 12 gerador) devolve saldo ao contrato e a reentrega (7/13 da
    /// liberação de devolução) volta a consumi-lo; o extrato rotula cada uma, sem confundir com compra.
    /// </summary>
    [Theory]
    [InlineData(StorageTransactionType.SalesShipmentReturn, "Devolução")]
    [InlineData(StorageTransactionType.SalesShipment, "Reentrega")]
    [InlineData(StorageTransactionType.WarehouseLoss, "Reentrega (perda)")]
    public void Sales_return_movements_are_labelled(StorageTransactionType type, string expected) =>
        Assert.Equal(expected, ContractStatementReportService.PurchaseMovement(type));

    [Fact]
    public async Task Unknown_contract_is_not_found()
    {
        var db = TestDb.CreateUnitOfWork();
        await Assert.ThrowsAsync<NotFoundException>(() => Service(db).PurchaseAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<NotFoundException>(() => Service(db).SalesAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Sapb1_blanks_the_icms_column()
    {
        var db = TestDb.CreateUnitOfWork();
        var c = Purchase();
        var nf = PurchaseNf("10", PurchaseInvoiceType.Normal, new DateTime(2026, 8, 2));
        db.Context.PurchaseContracts.Add(c);
        db.Context.PurchaseInvoices.Add(nf);
        db.Context.PurchaseInvoicesItems.Add(PurchaseNfItem(nf, c, 10m, 2m, icms: 5m));
        await db.Context.SaveChangesAsync();
        var recorder = new RecordingFastReportService();

        await Service(db, recorder, "SAPB1").ExecuteAsync(ContractStatementSide.Purchase, c.Key);

        Assert.Equal("ContractStatement.frx", recorder.LastReportName);
        var row = Assert.Single(Assert.IsAssignableFrom<ICollection<ContractStatementRowDto>>(recorder.LastData));
        Assert.Equal((0m, ""), (row.A2, row.HA2));
        Assert.Equal(false, recorder.LastParameters![FastReportService.StandaloneParameter]);
        Assert.Equal("EXTRATO DO CONTRATO DE COMPRA", recorder.LastParameters["pTitle"]);
    }
}
