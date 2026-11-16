using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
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

    [Fact]
    public void Acoes_de_leitura_bloqueiam_expand()
    {
        var actions = typeof(LegacyNfesController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<EnableQueryAttribute>() != null).ToList();

        Assert.NotEmpty(actions);
        Assert.All(actions, m =>
            Assert.Equal(AllowedQueryOptions.None,
                m.GetCustomAttribute<EnableQueryAttribute>()!.AllowedQueryOptions & AllowedQueryOptions.Expand));
    }

    [Fact]
    public void Rota_de_eventos_nunca_devolve_xml()
    {
        var db = TestDb.CreateUnitOfWork();
        var note = new LegacyNfe { Number = 1, Series = 1, AccessKey = new string('2', 44) };
        note.Events.Add(new LegacyNfeEvent { Sequence = 1, Description = "Cancelamento", Xml = "<evento/>" });
        db.Context.LegacyNfes.Add(note);
        db.Context.SaveChanges();

        var events = new LegacyNfeGetService(db).QueryEvents(note.Key).ToList();

        Assert.Single(events);
        Assert.All(events, e => Assert.Null(e.Xml));
    }

    [Fact]
    public void Lista_traduz_HasXml_para_SQL_sem_selecionar_a_coluna_Xml()
    {
        // Provedor SQL Server só para gerar o SQL (nada conecta).
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=model_only;").Options);
        var service = new LegacyNfeGetService(new UnitOfWork(context));

        var filtered = service.Query().Where(x => x.HasXml == true).ToQueryString();
        var ordered = service.Query().OrderBy(x => x.HasXml).ToQueryString();

        Assert.Contains("[Xml] IS NOT NULL", filtered);
        Assert.Contains("[Xml] IS NOT NULL", ordered);
        // Dentro do SELECT só aparece em predicado/CASE, nunca como coluna projetada.
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"\[\w+\]\.\[Xml\]\s*(,|FROM)"), filtered);
    }
}
