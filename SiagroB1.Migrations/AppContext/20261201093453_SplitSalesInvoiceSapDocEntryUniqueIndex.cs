using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class SplitSalesInvoiceSapDocEntryUniqueIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SALES_INVOICES_SapDocEntry",
                table: "SALES_INVOICES");

            migrationBuilder.CreateIndex(
                name: "IX_SALES_INVOICES_SapDocEntry",
                table: "SALES_INVOICES",
                column: "SapDocEntry",
                unique: true,
                filter: "[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [InvoiceStatus] <> 3 AND [IsNfeReturn] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_SALES_INVOICES_SapDocEntry_Return",
                table: "SALES_INVOICES",
                column: "SapDocEntry",
                unique: true,
                filter: "[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [InvoiceStatus] <> 3 AND [IsNfeReturn] = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SALES_INVOICES_SapDocEntry",
                table: "SALES_INVOICES");

            migrationBuilder.DropIndex(
                name: "IX_SALES_INVOICES_SapDocEntry_Return",
                table: "SALES_INVOICES");

            migrationBuilder.CreateIndex(
                name: "IX_SALES_INVOICES_SapDocEntry",
                table: "SALES_INVOICES",
                column: "SapDocEntry",
                unique: true,
                filter: "[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2 AND [InvoiceStatus] <> 3");
        }
    }
}
