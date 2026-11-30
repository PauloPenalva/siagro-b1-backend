using SiagroB1.Application.Services.SalesInvoices;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>Bloco de observações com os dados da carga (GAC-1226 parte B): a função pura que o compõe.</summary>
public class SalesInvoiceLoadRemarksTests
{
    private static LoadRemarksData Nothing() => new(null, null, null, null, null, null, null, null);

    [Fact]
    public void Full_block_follows_the_fixed_order()
    {
        var block = SalesInvoiceLoadRemarks.Compose(new("TERMINAL XYZ", "12345678000190", "ROD BR 277 KM 10, PARANAGUA/PR",
            "JOAO DA SILVA", "12345678901", "9876543210", "AAA1B23/CCC4D56", "ARMAZEM CENTRAL, CASCAVEL/PR"));

        Assert.Equal(
            "LOCAL DE ENTREGA: TERMINAL XYZ, CNPJ 12345678000190, ROD BR 277 KM 10, PARANAGUA/PR | " +
            "MOTORISTA: JOAO DA SILVA, CPF 12345678901, CNH 9876543210 | PLACA REBOQUE: AAA1B23/CCC4D56 | " +
            "LOCAL DE CARREGAMENTO: ARMAZEM CENTRAL, CASCAVEL/PR", block);
    }

    [Fact]
    public void Missing_parts_are_omitted()
    {
        var block = SalesInvoiceLoadRemarks.Compose(Nothing() with { DriverName = "JOAO DA SILVA", DriverDocument = "12345678901" });

        Assert.Equal("MOTORISTA: JOAO DA SILVA, CPF 12345678901", block);
    }

    [Fact]
    public void Blank_values_count_as_missing()
    {
        var block = SalesInvoiceLoadRemarks.Compose(Nothing() with { DriverName = "  ", TrailerPlates = " AAA1B23 " });

        Assert.Equal("PLACA REBOQUE: AAA1B23", block);
    }

    [Fact]
    public void Eleven_digit_delivery_document_is_labeled_as_cpf()
    {
        var block = SalesInvoiceLoadRemarks.Compose(Nothing() with { DeliveryName = "FAZENDA BOA", DeliveryTaxId = "12345678901" });

        Assert.Equal("LOCAL DE ENTREGA: FAZENDA BOA, CPF 12345678901", block);
    }

    [Fact]
    public void Nothing_to_say_returns_null() => Assert.Null(SalesInvoiceLoadRemarks.Compose(Nothing()));

    [Fact]
    public void Append_puts_the_block_after_the_existing_text()
    {
        Assert.Equal("texto do operador | MOTORISTA: JOAO",
            SalesInvoiceLoadRemarks.Append("texto do operador", "MOTORISTA: JOAO"));
        Assert.Equal("MOTORISTA: JOAO", SalesInvoiceLoadRemarks.Append(null, "MOTORISTA: JOAO"));
        Assert.Equal("texto", SalesInvoiceLoadRemarks.Append("texto", null));
    }

    [Fact]
    public void Append_over_the_limit_is_refused()
    {
        var current = new string('A', SalesInvoiceLoadRemarks.MaxLength - 5);

        var e = Assert.Throws<DefaultException>(() => SalesInvoiceLoadRemarks.Append(current, "MOTORISTA: JOAO"));

        Assert.Equal("As observações da nota passariam de 5000 caracteres com os dados da carga. Reduza o texto digitado.", e.Message);
    }

    [Fact]
    public void Append_exactly_at_the_limit_is_accepted()
    {
        var current = new string('A', SalesInvoiceLoadRemarks.MaxLength - 6);

        Assert.Equal(SalesInvoiceLoadRemarks.MaxLength, SalesInvoiceLoadRemarks.Append(current, "XXX").Length);
    }
}
