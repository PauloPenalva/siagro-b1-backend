using System.Reflection;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SiagroB1.Migrations.AppContext;

namespace SiagroB1.Application.Tests.Sap.ReceivedDocuments;

/// <summary>Lê as operações do <c>Down</c> de <see cref="AddSapReceivedDocuments"/> sem tocar no banco.</summary>
public class SapReceivedDocumentsMigrationTests
{
    /// <summary>Sem a coluna Source, a linha do add-on passaria por linha da SEFAZ no próximo Up.</summary>
    [Fact]
    public void Down_deletes_the_addon_rows_before_dropping_the_source_column()
    {
        var builder = new MigrationBuilder(activeProvider: null);
        typeof(AddSapReceivedDocuments).GetMethod("Down", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(new AddSapReceivedDocuments(), [builder]);
        var operations = builder.Operations.ToList();

        var delete = operations.FindIndex(o => o is SqlOperation { Sql: "DELETE FROM [RECEIVED_DFES] WHERE [Source] = 1;" });
        var drop = operations.FindIndex(o => o is DropColumnOperation { Table: "RECEIVED_DFES", Name: "Source" });

        Assert.InRange(delete, 0, drop - 1);
    }
}
