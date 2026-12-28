using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddReceivedDfeFutureDeliveryRoleToInboxIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_PurchaseInvoiceDocEntry",
                table: "RECEIVED_DFES");

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_PurchaseInvoiceDocEntry",
                table: "RECEIVED_DFES",
                column: "PurchaseInvoiceDocEntry")
                .Annotation("SqlServer:Include", new[] { "Source", "CoverageSituation", "FutureDeliveryRole" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_PurchaseInvoiceDocEntry",
                table: "RECEIVED_DFES");

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_PurchaseInvoiceDocEntry",
                table: "RECEIVED_DFES",
                column: "PurchaseInvoiceDocEntry")
                .Annotation("SqlServer:Include", new[] { "Source", "CoverageSituation" });
        }
    }
}
