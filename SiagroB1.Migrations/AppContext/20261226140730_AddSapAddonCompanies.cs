using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddSapAddonCompanies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "RecheckCursor",
                table: "SAP_RECEIVED_DOCUMENT_SYNC_STATE",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "SAP_ADDON_COMPANIES",
                columns: table => new
                {
                    CompanyId = table.Column<int>(type: "int", nullable: false),
                    RecipientTaxId = table.Column<string>(type: "VARCHAR(14)", nullable: true),
                    BranchCode = table.Column<string>(type: "VARCHAR(14)", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SAP_ADDON_COMPANIES", x => x.CompanyId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SAP_ADDON_COMPANIES");

            migrationBuilder.DropColumn(
                name: "RecheckCursor",
                table: "SAP_RECEIVED_DOCUMENT_SYNC_STATE");
        }
    }
}
