using System.Text.Json;
using SiagroB1.Domain.Dtos;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Application.Tests.PurchaseFiscalReconciliations;

/// <summary>
/// As funções da conciliação devolvem <c>IActionResult</c> cru: sem <c>[JsonPropertyName]</c> o ASP.NET serializa em
/// camelCase e o enum como inteiro, e a tela (tipos PascalCase, enum por nome) lê undefined sem erro nenhum.
/// </summary>
public class FiscalReconciliationDtoSerializationTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static TheoryData<object> Dtos => new()
    {
        new FiscalReconciliationTransactionDto { Links = [new FiscalReconciliationLinkDto()] },
        new FiscalReconciliationInvoiceLineDto(),
        new FiscalReconciliationLinkDto(),
        new FiscalReconciliationPairDto(),
    };

    [Theory]
    [MemberData(nameof(Dtos))]
    public void Every_property_keeps_its_pascal_case_name(object dto)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(dto, dto.GetType(), Web));
        var expected = dto.GetType().GetProperties().Select(p => p.Name).Order().ToList();

        Assert.Equal(expected, doc.RootElement.EnumerateObject().Select(p => p.Name).Order().ToList());
    }

    /// <summary>GAC-1226 A1: com a cobertura de compra ligada, o vínculo traz R$, situação e contrato; desligada, nulos.</summary>
    [Fact]
    public void Link_serializes_the_coverage_fields_in_pascal_case()
    {
        var json = JsonSerializer.Serialize(new FiscalReconciliationLinkDto { Amount = 1_234.5m, Status = "Ativo", ContractCode = "PC-1" }, Web);
        var empty = JsonSerializer.Serialize(new FiscalReconciliationLinkDto(), Web);

        Assert.Contains("\"Amount\":1234.5", json);
        Assert.Contains("\"Status\":\"Ativo\"", json);
        Assert.Contains("\"ContractCode\":\"PC-1\"", json);
        Assert.Contains("\"Amount\":null", empty);
        Assert.Contains("\"Status\":null", empty);
        Assert.Contains("\"ContractCode\":null", empty);
    }

    [Fact]
    public void Enums_are_serialized_by_name()
    {
        var tx = JsonSerializer.Serialize(new FiscalReconciliationTransactionDto
        {
            TransactionType = StorageTransactionType.PurchaseDischargeGain, Status = FiscalReconciliationStatus.Partial,
        }, Web);
        var line = JsonSerializer.Serialize(new FiscalReconciliationInvoiceLineDto { InvoiceType = PurchaseInvoiceType.Return }, Web);

        Assert.Contains("\"TransactionType\":\"PurchaseDischargeGain\"", tx);
        Assert.Contains("\"Status\":\"Partial\"", tx);
        Assert.Contains("\"InvoiceType\":\"Return\"", line);
    }
}
