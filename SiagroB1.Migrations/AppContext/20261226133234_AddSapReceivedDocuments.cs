using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddSapReceivedDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "AddonDocumentId",
                table: "RECEIVED_DFES",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AddonStatusId",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CardCode",
                table: "RECEIVED_DFES",
                type: "VARCHAR(15)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Cfop",
                table: "RECEIVED_DFES",
                type: "VARCHAR(10)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CoverageSituation",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Number",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OperationConfirmedAt",
                table: "RECEIVED_DFES",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OperationNature",
                table: "RECEIVED_DFES",
                type: "VARCHAR(200)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapDocEntry",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapDocType",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SapIsDraft",
                table: "RECEIVED_DFES",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "SapPostedAt",
                table: "RECEIVED_DFES",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SapPostedBy",
                table: "RECEIVED_DFES",
                type: "VARCHAR(100)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Series",
                table: "RECEIVED_DFES",
                type: "VARCHAR(3)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Source",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "SapAdopted",
                table: "PURCHASE_INVOICES",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "SAP_RECEIVED_DOCUMENT_SYNC_STATE",
                columns: table => new
                {
                    Key = table.Column<int>(type: "int", nullable: false),
                    LastDocumentId = table.Column<long>(type: "bigint", nullable: false),
                    LastEventId = table.Column<long>(type: "bigint", nullable: false),
                    LastStatusHistoryId = table.Column<long>(type: "bigint", nullable: false),
                    StartDate = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastRunAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastSuccessAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "NVARCHAR(500)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SAP_RECEIVED_DOCUMENT_SYNC_STATE", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_AddonDocumentId",
                table: "RECEIVED_DFES",
                column: "AddonDocumentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Sem a coluna Source, as linhas copiadas do add-on passariam por linhas da SEFAZ. São só cópia: num novo Up a
            // sincronização as traz de volta. Nenhuma FK aponta para esta tabela.
            migrationBuilder.Sql("DELETE FROM [RECEIVED_DFES] WHERE [Source] = 1;");

            migrationBuilder.DropTable(
                name: "SAP_RECEIVED_DOCUMENT_SYNC_STATE");

            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_AddonDocumentId",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "AddonDocumentId",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "AddonStatusId",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "CardCode",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "Cfop",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "CoverageSituation",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "Number",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "OperationConfirmedAt",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "OperationNature",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "SapDocEntry",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "SapDocType",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "SapIsDraft",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "SapPostedAt",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "SapPostedBy",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "Series",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "SapAdopted",
                table: "PURCHASE_INVOICES");
        }
    }
}
