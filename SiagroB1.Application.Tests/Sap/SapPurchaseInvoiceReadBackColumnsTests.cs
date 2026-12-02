using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Infra.Context;
using static SiagroB1.Application.Tests.Sap.PurchaseInvoiceSapScenario;

namespace SiagroB1.Application.Tests.Sap;

/// <summary>
/// Revisão final BE-C1 (confirmado no SAP real): a leitura de volta copiava o <c>PCH1.CSTCode</c> ("0.51", 4 caracteres) para
/// <c>CstIcms</c> VARCHAR(3) e o SaveChanges estourava DEPOIS de a nota existir. O InMemory não acusa truncamento: estes
/// testes leem o tamanho de cada coluna no MODELO do EF (provedor SqlServer, sem conexão) e conferem o que foi gravado.
/// </summary>
public class SapPurchaseInvoiceReadBackColumnsTests
{
    [Theory]
    [InlineData("0.51", "51")]
    [InlineData("0.90", "90")]
    [InlineData("0.00", "00")]
    [InlineData("0.41", "41")]
    [InlineData("0.40", "40")]
    [InlineData("0.60", "60")]
    [InlineData("0.20", "20")]
    public async Task Sap_icms_cst_is_stored_as_the_siagro_cst_with_the_goods_origin(string sapCst, string siagroCst)
    {
        var s = await CreateAsync();
        s.AdjustSapLine = l => l.CstCode = sapCst;

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.SapPendingReason);
        var line = Assert.Single(saved.Items);
        // O formato dos outros fluxos do Siagro (XML do fornecedor, motor fiscal): CST de 2 dígitos + origem à parte.
        Assert.Equal((siagroCst, (byte?)0), (line.CstIcms, line.GoodsOrigin));
        await AssertEverythingFitsTheColumnsAsync(s);
    }

    [Fact]
    public async Task Null_sap_icms_cst_confirms_without_cst_and_without_warning()
    {
        var s = await CreateAsync();
        s.AdjustSapLine = l => l.CstCode = null;

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Null(saved.SapPendingReason);
        Assert.Null(Assert.Single(saved.Items).CstIcms);
        await AssertEverythingFitsTheColumnsAsync(s);
    }

    /// <summary>
    /// Defesa geral: texto do SAP que não cabe na coluna nunca vira exceção de banco depois de a nota existir — o campo fica
    /// vazio e o documento confirma com o aviso do imposto.
    /// </summary>
    [Theory]
    [InlineData("cst")]
    [InlineData("cfop")]
    [InlineData("tax-code")]
    [InlineData("pis")]
    [InlineData("cofins")]
    public async Task Sap_text_longer_than_the_column_leaves_the_field_empty_and_confirms_with_the_tax_warning(string field)
    {
        var s = await CreateAsync();
        s.AdjustSapLine = l =>
        {
            switch (field)
            {
                case "cst": l.CstCode = "0.5100"; break;
                case "cfop": l.CfopCode = "1.102A"; break;
                case "tax-code": l.TaxCode = "1102-F01X"; break;
                case "pis": l.CstPis = "0050"; break;
                case "cofins": l.CstCofins = "0050"; break;
            }
        };

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal((int?)DocEntry, saved.SapDocEntry);
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, saved.SapPendingReason);
        var line = Assert.Single(saved.Items);
        var value = field switch
        {
            "cst" => line.CstIcms,
            "cfop" => line.Cfop,
            "tax-code" => line.SapTaxCode,
            "pis" => line.CstPis,
            _ => line.CstCofins,
        };
        Assert.Null(value);
        // O que cabe foi gravado.
        Assert.Equal(180m, line.IcmsValue);
        await AssertEverythingFitsTheColumnsAsync(s);
    }

    [Fact]
    public async Task Malformed_sap_icms_cst_leaves_the_cst_empty_with_the_tax_warning()
    {
        var s = await CreateAsync();
        s.AdjustSapLine = l => l.CstCode = "X.5";

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.Equal(SapPurchaseInvoicePostService.TaxReadFailedMessage, saved.SapPendingReason);
        Assert.Null(Assert.Single(saved.Items).CstIcms);
    }

    /// <summary>
    /// O aviso de duas notas vivas cita todas as outras e o pedido de efetivação incerto leva a mensagem de negócio: os dois
    /// textos cabem nas colunas mesmo no pior caso.
    /// </summary>
    [Fact]
    public async Task Long_two_live_notes_warning_fits_the_pending_reason_column()
    {
        var s = await CreateAsync();
        var inner = s.Sap.BeforeConvert!;
        s.Sap.BeforeConvert = draft =>
        {
            inner(draft);
            // Mais 120 notas vivas da mesma nota digitadas à mão (o pior caso do texto).
            for (var i = 0; i < 120; i++)
                s.AddNote(200000 + i, 9_000_000 + i);
            s.SapDb.SaveChanges();
        };

        await s.ConfirmAsync();

        var saved = await s.LoadAsync();
        Assert.Equal(InvoiceStatus.Confirmed, saved.InvoiceStatus);
        Assert.StartsWith("Há mais de uma nota de entrada viva", saved.SapPendingReason);
        await AssertEverythingFitsTheColumnsAsync(s);
    }

    /// <summary>Recusa do SAP com texto enorme: o pedido (a faixa do documento) guarda o começo, nunca estoura a coluna.</summary>
    [Fact]
    public async Task Long_sap_refusal_fits_the_request_log()
    {
        var s = await CreateAsync();
        var refusal = "Período bloqueado " + new string('x', 3000);
        s.Sap.FailCreateWith = new SiagroB1.Domain.Exceptions.DefaultException(refusal);

        await Assert.ThrowsAsync<SiagroB1.Domain.Exceptions.DefaultException>(() => s.ConfirmAsync());

        var create = Assert.Single(await s.RequestsAsync());
        Assert.StartsWith("Período bloqueado ", create.LastError);
        await AssertEverythingFitsTheColumnsAsync(s);
    }

    /// <summary>
    /// Toda coluna de texto do documento, das linhas e dos pedidos ao SAP: o valor gravado cabe no tamanho que o MODELO do EF
    /// declara (<c>VARCHAR(n)</c>/<c>NVARCHAR(n)</c>, ou <c>HasMaxLength</c>).
    /// </summary>
    internal static async Task AssertEverythingFitsTheColumnsAsync(PurchaseInvoiceSapScenario s)
    {
        using var model = ModelOnlyContext();
        var saved = await s.LoadAsync();
        var problems = new List<string>();
        Check(model.Model, saved, problems);
        foreach (var line in saved.Items)
            Check(model.Model, line, problems);
        foreach (var request in await s.RequestsAsync())
            Check(model.Model, request, problems);

        Assert.True(problems.Count == 0, "Valores maiores que a coluna:\n" + string.Join("\n", problems));
    }

    private static void Check<T>(IModel model, T entity, List<string> problems) where T : class
    {
        var type = model.FindEntityType(typeof(T))!;
        // RR7: DECIMAL(p,s) — a parte inteira cabe em p - s dígitos.
        foreach (var property in type.GetProperties().Where(p => p.ClrType == typeof(decimal) && p.PropertyInfo is not null))
        {
            var columnType = (string?)property.FindAnnotation("Relational:ColumnType")?.Value;
            var match = columnType is null ? Match.Empty : Regex.Match(columnType, @"^\s*DECIMAL\s*\(\s*(\d+)\s*,\s*(\d+)\s*\)",
                RegexOptions.IgnoreCase);
            if (!match.Success)
                continue;
            var integerDigits = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
                                - int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var value = (decimal)property.PropertyInfo!.GetValue(entity)!;
            if (Math.Abs(decimal.Truncate(value)).ToString(CultureInfo.InvariantCulture).Length > integerDigits)
                problems.Add($"{typeof(T).Name}.{property.Name} ({columnType}): {value}");
        }

        foreach (var property in type.GetProperties().Where(p => p.ClrType == typeof(string) && p.PropertyInfo is not null))
        {
            if (MaxLength(property) is not { } max)
                continue;
            var value = (string?)property.PropertyInfo!.GetValue(entity);
            if (value is not null && value.Length > max)
                problems.Add($"{typeof(T).Name}.{property.Name} ({max}): \"{value}\" ({value.Length})");
        }
    }

    private static int? MaxLength(IProperty property)
    {
        if (property.GetMaxLength() is { } declared)
            return declared;
        var columnType = (string?)property.FindAnnotation("Relational:ColumnType")?.Value;
        if (columnType is null)
            return null;
        var match = Regex.Match(columnType, @"^\s*N?(VAR)?CHAR\s*\(\s*(\d+)\s*\)", RegexOptions.IgnoreCase);
        return match.Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Os tamanhos que a leitura de volta usa são os do modelo (uma mudança de coluna quebra aqui, não no SAP).</summary>
    [Fact]
    public void Read_back_limits_match_the_model_columns()
    {
        using var model = ModelOnlyContext();
        var line = model.Model.FindEntityType(typeof(PurchaseInvoiceItem))!;

        Assert.Equal(MaxLength(line.FindProperty(nameof(PurchaseInvoiceItem.Cfop))!), SapPurchaseInvoicePostService.CfopMaxLength);
        Assert.Equal(MaxLength(line.FindProperty(nameof(PurchaseInvoiceItem.SapTaxCode))!),
            SapPurchaseInvoicePostService.SapTaxCodeMaxLength);
        Assert.Equal(MaxLength(line.FindProperty(nameof(PurchaseInvoiceItem.CstIcms))!), SapPurchaseInvoicePostService.CstMaxLength);
        Assert.Equal(MaxLength(line.FindProperty(nameof(PurchaseInvoiceItem.CstPis))!), SapPurchaseInvoicePostService.CstMaxLength);
        Assert.Equal(MaxLength(line.FindProperty(nameof(PurchaseInvoiceItem.CstCofins))!), SapPurchaseInvoicePostService.CstMaxLength);
    }

    private static AppDbContext ModelOnlyContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlServer("Server=model-inspection-only;Database=none").Options);
}
