using System.Reflection;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Context;
using SiagroB1.Web.Controllers;

namespace SiagroB1.Application.Tests.SalesInvoices;

/// <summary>
/// A lista unificada de saídas (Siagro + legado) é uma VIEW só leitura. Protege o mapeamento (sem
/// tabela, para não entrar nas migrations geradas) e a ausência de escrita no controller.
/// </summary>
public class SalesInvoiceListRowsModelTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=model-inspection-only;Database=none").Options;
        return new AppDbContext(options);
    }

    [Fact]
    public void SalesInvoiceListRow_is_a_read_only_view()
    {
        using var context = CreateContext();

        var entityType = context.Model.FindEntityType(typeof(SalesInvoiceListRow));
        Assert.NotNull(entityType);
        Assert.Equal("SALES_INVOICE_LIST_ROWS", entityType.GetViewName());
        Assert.Null(entityType.GetTableName());

        var writeMethods = typeof(SalesInvoiceListRowsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .Where(n => n is "Post" or "Patch" or "Put" or "Delete")
            .ToList();
        Assert.Empty(writeMethods);
    }
}
