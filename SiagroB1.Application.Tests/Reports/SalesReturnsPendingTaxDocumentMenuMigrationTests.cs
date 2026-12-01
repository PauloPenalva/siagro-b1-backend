using System.Reflection;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SiagroB1.Migrations.CommonContext;

namespace SiagroB1.Application.Tests.Reports;

/// <summary>
/// Lê as operações da migration <see cref="AddSalesReturnsPendingTaxDocumentMenu"/> sem tocar no banco: o item
/// do relatório "Devoluções com nota pendente" (GAC-1226) nasce em Relatórios, ao lado de "Devoluções de Venda",
/// visível nos dois modos e liberado ao ADMIN.
/// </summary>
public class SalesReturnsPendingTaxDocumentMenuMigrationTests
{
    private const string Key = "salesReturnsPendingTaxDocumentReport";

    private static IReadOnlyList<MigrationOperation> Operations(string method)
    {
        var builder = new MigrationBuilder(activeProvider: null);
        typeof(AddSalesReturnsPendingTaxDocumentMenu)
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(new AddSalesReturnsPendingTaxDocumentMenu(), [builder]);
        return builder.Operations;
    }

    private static object? Value(InsertDataOperation op, string column) =>
        op.Values[0, Array.IndexOf(op.Columns, column)];

    [Fact]
    public void Creates_report_item_under_reports_visible_in_both_modes()
    {
        var item = Operations("Up").OfType<InsertDataOperation>().Single(o => o.Table == "MENU_ITEMS");

        Assert.Equal(Key, Value(item, "Key"));
        Assert.Equal("Devoluções com nota pendente", Value(item, "Title"));
        Assert.Equal("reports", Value(item, "ParentKey"));
        Assert.Equal("sap-icon://folder-blank", Value(item, "Icon"));
        Assert.Equal(11, Value(item, "Order"));
        Assert.Equal(false, Value(item, "StandaloneOnly"));
    }

    [Fact]
    public void Grants_admin_and_touches_nothing_else()
    {
        var ops = Operations("Up");
        Assert.Equal(2, ops.Count);
        var roleMenu = ops.OfType<InsertDataOperation>().Single(o => o.Table == "ROLE_MENUS");
        Assert.Equal("ADMIN", Value(roleMenu, "RoleCode"));
        Assert.Equal(Key, Value(roleMenu, "MenuItemKey"));
    }

    [Fact]
    public void Down_deletes_role_menu_before_menu_item()
    {
        var deletes = Operations("Down").OfType<DeleteDataOperation>().ToList();
        Assert.Equal(2, deletes.Count);
        Assert.Equal("ROLE_MENUS", deletes[0].Table);
        Assert.Equal("MENU_ITEMS", deletes[1].Table);
    }
}
