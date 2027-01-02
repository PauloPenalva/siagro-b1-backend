using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddBusinessPartnerIntegrationKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IntegrationKey",
                table: "BUSINESS_PARTNERS",
                type: "VARCHAR(20)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_BUSINESS_PARTNERS_IntegrationKey",
                table: "BUSINESS_PARTNERS",
                column: "IntegrationKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BUSINESS_PARTNERS_IntegrationKey",
                table: "BUSINESS_PARTNERS");

            migrationBuilder.DropColumn(
                name: "IntegrationKey",
                table: "BUSINESS_PARTNERS");
        }
    }
}
