using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using SiagroB1.Application.Services.LegacyNfes;
using SiagroB1.Application.Tests.Support;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Web.Controllers;

namespace SiagroB1.Application.Tests.Invoices;

/// <summary>Leitura do histórico de NF-e do legado: a lista nunca traz o XML e o controller é só leitura.</summary>
public class LegacyNfeGetServiceTests
{
    private static (LegacyNfeGetService Service, LegacyNfe Note) Seed(string? xml)
    {
        var db = TestDb.CreateUnitOfWork();
        var note = new LegacyNfe { Number = 123, Series = 1, AccessKey = new string('1', 44), Xml = xml };
        db.Context.LegacyNfes.Add(note);
        db.Context.SaveChanges();
        return (new LegacyNfeGetService(db), note);
    }

    [Fact]
    public void Lista_nao_traz_o_xml()
    {
        var (service, _) = Seed("<nfe/>");

        var row = Assert.Single(service.Query().ToList());

        Assert.Null(row.Xml);
        Assert.True(row.HasXml);
    }

    [Fact]
    public void Lista_marca_HasXml_falso_sem_xml()
    {
        var (service, _) = Seed(null);

        Assert.False(Assert.Single(service.Query().ToList()).HasXml);
    }

    [Fact]
    public async Task GetXmlAsync_nota_sem_xml_lanca_NotFoundException()
    {
        var (service, note) = Seed(null);

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetXmlAsync(note.Key));
    }

    [Fact]
    public async Task GetXmlAsync_chave_inexistente_lanca_NotFoundException()
    {
        var (service, _) = Seed("<nfe/>");

        await Assert.ThrowsAsync<NotFoundException>(() => service.GetXmlAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task GetXmlAsync_devolve_nome_numero_serie()
    {
        var (service, note) = Seed("<nfe/>");

        var (fileName, xml) = await service.GetXmlAsync(note.Key);

        Assert.Equal("123-1.xml", fileName);
        Assert.Equal("<nfe/>", xml);
    }

    [Fact]
    public void Controller_nao_expoe_metodo_de_escrita()
    {
        var writes = typeof(LegacyNfesController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name is "Post" or "Put" or "Patch" or "Delete"
                        || m.GetCustomAttributes().Any(a => a is HttpPostAttribute or HttpPatchAttribute or HttpPutAttribute or HttpDeleteAttribute))
            .ToList();

        Assert.Empty(writes);
    }
}
