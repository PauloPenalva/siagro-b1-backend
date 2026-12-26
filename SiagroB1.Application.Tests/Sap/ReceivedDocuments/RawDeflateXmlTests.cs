using System.IO.Compression;
using System.Text;
using SiagroB1.Application.Services.SAP.ReceivedDocuments;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

public class RawDeflateXmlTests
{
    private const string Xml = "<nfeProc><emit><xNome>Fazenda São João</xNome></emit></nfeProc>";

    private static readonly byte[] ExpectedUtf8 = Encoding.UTF8.GetBytes(Xml); // sem BOM

    /// <summary>Como o add-on grava o XmlFile: DEFLATE cru, sem cabeçalho.</summary>
    private static byte[] Deflate(byte[] content)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionMode.Compress, leaveOpen: true))
            deflate.Write(content);
        return output.ToArray();
    }

    [Fact]
    public void Inflates_raw_deflate_utf8()
    {
        Assert.Equal(ExpectedUtf8, RawDeflateXml.Inflate(Deflate(ExpectedUtf8)));
        // Com BOM de UTF-8 na origem, o BOM não sobra na saída.
        Assert.Equal(ExpectedUtf8, RawDeflateXml.Inflate(Deflate([0xEF, 0xBB, 0xBF, .. ExpectedUtf8])));
    }

    [Fact]
    public void Inflates_utf16_with_bom_and_returns_utf8()
    {
        byte[] utf16 = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Xml)];

        Assert.Equal(ExpectedUtf8, RawDeflateXml.Inflate(Deflate(utf16)));
        Assert.Equal(Xml, RawDeflateXml.ToText(utf16));
    }

    [Fact]
    public void Inflates_utf16_without_bom()
    {
        Assert.Equal(ExpectedUtf8, RawDeflateXml.Inflate(Deflate(Encoding.Unicode.GetBytes(Xml))));
    }

    [Fact]
    public void Returns_null_for_null_or_empty()
    {
        Assert.Null(RawDeflateXml.Inflate(null));
        Assert.Null(RawDeflateXml.Inflate([]));
        Assert.Null(RawDeflateXml.Inflate(Deflate([])));
        Assert.Null(RawDeflateXml.ToText(null));
        Assert.Null(RawDeflateXml.ToText([]));
    }

    [Fact]
    public void Throws_DefaultException_for_corrupted_bytes()
    {
        // 0xFF no primeiro byte = tipo de bloco reservado: não é DEFLATE.
        var ex = Assert.Throws<DefaultException>(() => RawDeflateXml.Inflate([0xFF, 0xFF, 0xFF, 0xFF]));

        Assert.Equal("O XML guardado no add-on fiscal está corrompido.", ex.Message);
    }
}
