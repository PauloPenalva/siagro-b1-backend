using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddReceivedDfeInboxIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_AddonDocumentId",
                table: "RECEIVED_DFES");

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_AddonDocumentId",
                table: "RECEIVED_DFES",
                column: "AddonDocumentId")
                .Annotation("SqlServer:Include", new[] { "Source", "SapDocEntry", "SapIsDraft", "PurchaseInvoiceDocEntry", "Situation" });

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_PurchaseInvoiceDocEntry",
                table: "RECEIVED_DFES",
                column: "PurchaseInvoiceDocEntry")
                .Annotation("SqlServer:Include", new[] { "Source", "CoverageSituation" });

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_Source_ManifestationStatus_BranchCode_IssueDate",
                table: "RECEIVED_DFES",
                columns: new[] { "Source", "ManifestationStatus", "BranchCode", "IssueDate" },
                descending: new[] { false, false, false, true })
                .Annotation("SqlServer:Include", new[] { "Situation" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_AddonDocumentId",
                table: "RECEIVED_DFES");

            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_PurchaseInvoiceDocEntry",
                table: "RECEIVED_DFES");

            migrationBuilder.DropIndex(
                name: "IX_RECEIVED_DFES_Source_ManifestationStatus_BranchCode_IssueDate",
                table: "RECEIVED_DFES");

            migrationBuilder.CreateIndex(
                name: "IX_RECEIVED_DFES_AddonDocumentId",
                table: "RECEIVED_DFES",
                column: "AddonDocumentId");
        }
    }
}
