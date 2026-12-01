namespace SiagroB1.Application.Services.Nfe;

/// <summary>
/// Chave de acesso da NF-e (44 dígitos): cUF(1-2) AAMM(3-6) CNPJ(7-20) modelo(21-22) série(23-25) número(26-34)
/// tpEmis(35) cNF(36-43) DV(44). Validador puro; as partes só valem para chave que passou em
/// <see cref="HasValidCheckDigit"/>.
/// </summary>
public static class NfeAccessKey
{
    public const int Length = 44;

    /// <summary>44 dígitos e dígito verificador (módulo 11, pesos 2 a 9 da direita para a esquerda) conferindo.</summary>
    public static bool HasValidCheckDigit(string key)
    {
        if (key is null || key.Length != Length || !key.All(char.IsAsciiDigit))
            return false;

        var sum = 0;
        var weight = 2;
        for (var i = Length - 2; i >= 0; i--)
        {
            sum += (key[i] - '0') * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }

        var rest = sum % 11;
        var expected = rest is 0 or 1 ? 0 : 11 - rest;
        return key[Length - 1] - '0' == expected;
    }

    /// <summary>Modelo do documento (posições 21-22); "55" é a NF-e.</summary>
    public static string Model(string key) => key.Substring(20, 2);

    /// <summary>CNPJ do emitente (posições 7-20).</summary>
    public static string IssuerTaxId(string key) => key.Substring(6, 14);

    public static int Series(string key) => int.Parse(key.Substring(22, 3));

    public static int Number(string key) => int.Parse(key.Substring(25, 9));
}
