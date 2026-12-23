using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Tests.FiscalCoverage;

public class FiscalCoverageRulesTests
{
    private static readonly DateTime Start = new(2026, 1, 1);

    private static SalesInvoice Inv(Action<SalesInvoice>? tweak = null)
    {
        var i = new SalesInvoice
        {
            CardCode = "C1",
            InvoiceDate = new DateTime(2026, 6, 1),
            InvoiceStatus = InvoiceStatus.Confirmed,
            TaxDocumentKind = TaxDocumentKind.Nfe,
            NfeStatus = NfeStatus.Authorized,
        };
        tweak?.Invoke(i);
        return i;
    }

    public static IEnumerable<object[]> Cases() => new[]
    {
        new object[] { "other", Inv(i => i.TaxDocumentKind = TaxDocumentKind.Other), CoverageDocumentState.None, "Documento sem NF" },
        new object[] { "sem NF", Inv(i => i.WithoutTaxDocument = true), CoverageDocumentState.None, "Documento sem NF" },
        new object[] { "sem NF antes do início", Inv(i => { i.WithoutTaxDocument = true; i.InvoiceDate = new DateTime(2025, 12, 31); }), CoverageDocumentState.None, null! },
        new object[] { "antes do início", Inv(i => i.InvoiceDate = new DateTime(2025, 12, 31)), CoverageDocumentState.None, null! },
        new object[] { "status cancelada", Inv(i => i.InvoiceStatus = InvoiceStatus.Cancelled), CoverageDocumentState.Dead, "NF cancelada" },
        new object[] { "nfe cancelada", Inv(i => i.NfeStatus = NfeStatus.Cancelled), CoverageDocumentState.Dead, "NF cancelada" },
        new object[] { "nota sap cancelada", Inv(i => i.SapNoteCancelledAt = DateTime.Now), CoverageDocumentState.Dead, "NF cancelada" },
        new object[] { "status nulo", Inv(i => i.InvoiceStatus = null), CoverageDocumentState.Dead, "Confirmação estornada" },
        new object[] { "pendente", Inv(i => i.InvoiceStatus = InvoiceStatus.Pending), CoverageDocumentState.Dead, "Confirmação estornada" },
        new object[] { "autorizada", Inv(), CoverageDocumentState.Active, null! },
        new object[] { "devolvida autorizada", Inv(i => i.InvoiceStatus = InvoiceStatus.Returned), CoverageDocumentState.Active, null! },
        new object[] { "chave verificada", Inv(i => { i.NfeStatus = NfeStatus.None; i.FiscalKeyVerifiedAt = DateTime.Now; }), CoverageDocumentState.Active, null! },
        new object[] { "devolução de terceiro com número", Inv(i => { i.NfeStatus = NfeStatus.None; i.InvoiceType = SalesInvoiceType.Return; i.TaxDocumentIssuedByThirdParty = true; i.TaxDocumentNumber = "123"; }), CoverageDocumentState.Active, null! },
        new object[] { "devolução fiscal de terceiro com número", Inv(i => { i.NfeStatus = NfeStatus.None; i.InvoiceType = SalesInvoiceType.FiscalReturn; i.TaxDocumentIssuedByThirdParty = true; i.TaxDocumentNumber = "123"; }), CoverageDocumentState.Active, null! },
        new object[] { "devolução de terceiro sem número", Inv(i => { i.NfeStatus = NfeStatus.None; i.InvoiceType = SalesInvoiceType.Return; i.TaxDocumentIssuedByThirdParty = true; }), CoverageDocumentState.Pending, null! },
        new object[] { "processando", Inv(i => i.NfeStatus = NfeStatus.Processing), CoverageDocumentState.Pending, null! },
        new object[] { "rejeitada", Inv(i => i.NfeStatus = NfeStatus.Rejected), CoverageDocumentState.Pending, null! },
        new object[] { "denegada", Inv(i => i.NfeStatus = NfeStatus.Denied), CoverageDocumentState.Pending, null! },
        new object[] { "informada à mão", Inv(i => i.NfeStatus = NfeStatus.None), CoverageDocumentState.Pending, null! },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void StateOf_follows_the_table_of_5_3(string _, SalesInvoice invoice, CoverageDocumentState state, string? reason)
    {
        var r = FiscalCoverageRules.StateOf(invoice, Start);
        Assert.Equal(state, r.State);
        Assert.Equal(reason, r.Reason);
    }

    [Fact]
    public void Split_gives_the_rounding_rest_to_the_largest_part()
    {
        var r = FiscalCoverageRules.Split(100m, 100m, new[] { ("a", 1m), ("b", 1m), ("c", 1m) });
        Assert.Equal(new[] { 33.333m, 33.333m, 33.334m }, r.Select(x => x.Quantity));
        Assert.Equal(new[] { 33.33m, 33.33m, 33.34m }, r.Select(x => x.Amount));
        Assert.Equal(100m, r.Sum(x => x.Quantity));
        Assert.Equal(100m, r.Sum(x => x.Amount));
    }

    [Fact]
    public void Split_keeps_the_sign_of_a_return()
    {
        var r = FiscalCoverageRules.Split(-12000m, -24000m, new[] { ("a", 1m) });
        Assert.Single(r);
        Assert.Equal(-12000m, r[0].Quantity);
        Assert.Equal(-24000m, r[0].Amount);
    }

    [Fact]
    public void Split_refuses_zero_total_weight()
        => Assert.Throws<ArgumentException>(() => FiscalCoverageRules.Split(1m, 1m, new[] { ("a", 0m) }));

    [Fact]
    public void EnsureWithinLine_accepts_0_001_kg_over_and_refuses_one_cent_over()
    {
        FiscalCoverageRules.EnsureWithinLine(1000m, 2000m, 0m, 0m, 1000.001m, 2000m);
        var ex = Assert.Throws<DefaultException>(() =>
            FiscalCoverageRules.EnsureWithinLine(1000m, 2000m, 0m, 0m, 1000m, 2000.01m));
        Assert.Equal("O vínculo passa do saldo da NF. Disponível: 1.000,000 kg e R$ 2.000,00.", ex.Message);
        Assert.Throws<DefaultException>(() =>
            FiscalCoverageRules.EnsureWithinLine(1000m, 2000m, 0m, 0m, 1000.002m, 2000m));
        // devolução: módulo
        FiscalCoverageRules.EnsureWithinLine(-1000m, -2000m, -400m, -800m, -600m, -1200m);
    }
}
