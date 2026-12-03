using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddPurchaseInvoiceSapDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SapTaxCode",
                table: "PURCHASE_INVOICES_ITEMS",
                type: "VARCHAR(8)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapDocEntry",
                table: "PURCHASE_INVOICES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapDocNum",
                table: "PURCHASE_INVOICES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SapDraftEntry",
                table: "PURCHASE_INVOICES",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SapPendingAt",
                table: "PURCHASE_INVOICES",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SapPendingReason",
                table: "PURCHASE_INVOICES",
                type: "VARCHAR(500)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PURCHASE_INVOICES_SapDocEntry",
                table: "PURCHASE_INVOICES",
                column: "SapDocEntry",
                unique: true,
                filter: "[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PURCHASE_INVOICES_SapDocEntry",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapTaxCode",
                table: "PURCHASE_INVOICES_ITEMS");

            migrationBuilder.DropColumn(
                name: "SapDocEntry",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapDocNum",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapDraftEntry",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapPendingAt",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapPendingReason",
                table: "PURCHASE_INVOICES");
        }
    }
}
