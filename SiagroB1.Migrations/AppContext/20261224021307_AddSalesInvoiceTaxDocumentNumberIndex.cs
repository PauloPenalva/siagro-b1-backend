using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddSalesInvoiceTaxDocumentNumberIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_SALES_INVOICES_TaxDocumentNumber_TaxDocumentSeries_CardCode",
                table: "SALES_INVOICES",
                columns: new[] { "TaxDocumentNumber", "TaxDocumentSeries", "CardCode" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SALES_INVOICES_TaxDocumentNumber_TaxDocumentSeries_CardCode",
                table: "SALES_INVOICES");
        }
    }
}
