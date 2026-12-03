using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddSapSalesInvoiceIssuance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TrailerPlates",
                table: "SHIPMENT_LOADS",
                type: "VARCHAR(60)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapDraftEntry",
                table: "SALES_INVOICES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapNfSequenceCode",
                table: "BRANCHS",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SapWarehouseCode",
                table: "BRANCHS",
                type: "VARCHAR(8)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SAP_DOCUMENT_REQUESTS",
                columns: table => new
                {
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DocumentType = table.Column<int>(type: "int", nullable: false),
                    DocumentKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Operation = table.Column<int>(type: "int", nullable: false),
                    Reference = table.Column<string>(type: "VARCHAR(12)", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    SapDraftEntry = table.Column<int>(type: "int", nullable: true),
                    SapDocEntry = table.Column<int>(type: "int", nullable: true),
                    LastError = table.Column<string>(type: "VARCHAR(1000)", nullable: true),
                    CreatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SAP_DOCUMENT_REQUESTS", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SAP_DOCUMENT_REQUESTS_DocumentType_DocumentKey",
                table: "SAP_DOCUMENT_REQUESTS",
                columns: new[] { "DocumentType", "DocumentKey" });

            migrationBuilder.CreateIndex(
                name: "IX_SAP_DOCUMENT_REQUESTS_Reference",
                table: "SAP_DOCUMENT_REQUESTS",
                column: "Reference");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SAP_DOCUMENT_REQUESTS");

            migrationBuilder.DropColumn(
                name: "TrailerPlates",
                table: "SHIPMENT_LOADS");

            migrationBuilder.DropColumn(
                name: "SapDraftEntry",
                table: "SALES_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapNfSequenceCode",
                table: "BRANCHS");

            migrationBuilder.DropColumn(
                name: "SapWarehouseCode",
                table: "BRANCHS");
        }
    }
}
