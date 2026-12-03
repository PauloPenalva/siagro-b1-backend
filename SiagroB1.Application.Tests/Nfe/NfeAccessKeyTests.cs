using SiagroB1.Application.Services.Nfe;

namespace SiagroB1.Application.Tests.Nfe;

/// <summary>Validador puro da chave de acesso da NF-e (44 dígitos, DV módulo 11).</summary>
public class NfeAccessKeyTests
{
    private const string RealKey = "35261111735975000265550010001982381138560012";

    [Fact]
    public void Real_key_has_valid_check_digit_and_exposes_its_parts()
    {
        Assert.True(NfeAccessKey.HasValidCheckDigit(RealKey));
        Assert.Equal("55", NfeAccessKey.Model(RealKey));
        Assert.Equal("11735975000265", NfeAccessKey.IssuerTaxId(RealKey));
        Assert.Equal(1, NfeAccessKey.Series(RealKey));
        Assert.Equal(198238, NfeAccessKey.Number(RealKey));
    }

    [Fact]
    public void Changed_digit_breaks_the_check_digit()
    {
        var tampered = RealKey[..10] + "2" + RealKey[11..];
        Assert.False(NfeAccessKey.HasValidCheckDigit(tampered));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("3526111173597500026555001000198238113856001A")]
    [InlineData("352611117359750002655500100019823811385600123")]
    public void Wrong_length_or_non_digits_are_invalid(string key) =>
        Assert.False(NfeAccessKey.HasValidCheckDigit(key));

    [Fact]
    public void Null_is_invalid() => Assert.False(NfeAccessKey.HasValidCheckDigit(null!));
}
