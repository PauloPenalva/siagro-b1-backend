using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddProducerCounterNoteSapSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RuralProducerGroupCodes",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "VARCHAR(200)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SapWithheldAmount",
                table: "PURCHASE_INVOICES",
                type: "DECIMAL(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SapWithholdingCodes",
                table: "PURCHASE_INVOICES",
                type: "VARCHAR(100)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IssuesProducerCounterNote",
                table: "BRANCHS",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RuralProducerGroupCodes",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "SapWithheldAmount",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapWithholdingCodes",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "IssuesProducerCounterNote",
                table: "BRANCHS");
        }
    }
}
