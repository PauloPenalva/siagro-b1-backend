using System.IO.Compression;
using System.Text;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Application.Services.SAP.ReceivedDocuments;

/// <summary>O XML do add-on fiscal: DEFLATE cru (sem cabeçalho), em UTF-8 ou UTF-16LE.</summary>
public static class RawDeflateXml
{
    /// <summary>
    /// Descompacta e devolve o XML em UTF-8 sem BOM (o SupplierNfeXmlReader só lê UTF-8). Null se não houver conteúdo.
    /// </summary>
    public static byte[]? Inflate(byte[]? compressed)
    {
        if (compressed is not { Length: > 0 }) return null;

        using var output = new MemoryStream();
        try
        {
            using var input = new MemoryStream(compressed);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            deflate.CopyTo(output);
        }
        catch (InvalidDataException)
        {
            throw new DefaultException("O XML guardado no add-on fiscal está corrompido.");
        }

        var text = ToText(output.ToArray());
        return text is null ? null : Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Texto do XML já descompactado, com a detecção do InvOneFiscalDocumentSource: BOM primeiro (FF FE = UTF-16LE,
    /// EF BB BF = UTF-8); sem BOM, segundo byte 0 = UTF-16LE; senão UTF-8. O BOM não entra no texto.
    /// </summary>
    public static string? ToText(byte[]? xml)
    {
        if (xml is not { Length: > 0 }) return null;

        return xml is [0xFF, 0xFE, ..] ? Encoding.Unicode.GetString(xml, 2, xml.Length - 2)
            : xml is [0xEF, 0xBB, 0xBF, ..] ? Encoding.UTF8.GetString(xml, 3, xml.Length - 3)
            : xml.Length > 1 && xml[1] == 0 ? Encoding.Unicode.GetString(xml)
            : Encoding.UTF8.GetString(xml);
    }
}
