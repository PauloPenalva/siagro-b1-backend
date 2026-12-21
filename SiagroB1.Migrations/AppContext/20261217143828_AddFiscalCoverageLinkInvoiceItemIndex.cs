using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddFiscalCoverageLinkInvoiceItemIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "SalesInvoiceItemKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS");
        }
    }
}
