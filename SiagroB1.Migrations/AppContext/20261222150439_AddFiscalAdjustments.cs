using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddFiscalAdjustments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FiscalAdjustmentsEnabled",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ValueOnly",
                table: "SALES_INVOICES_ITEMS",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<Guid>(
                name: "SalesInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<string>(
                name: "AccountingReference",
                table: "FISCAL_COVERAGE_LINKS",
                type: "NVARCHAR(100)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AdjustmentReason",
                table: "FISCAL_COVERAGE_LINKS",
                type: "NVARCHAR(500)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FiscalAdjustmentsEnabled",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "ValueOnly",
                table: "SALES_INVOICES_ITEMS");

            migrationBuilder.DropColumn(
                name: "AccountingReference",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropColumn(
                name: "AdjustmentReason",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.AlterColumn<Guid>(
                name: "SalesInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);
        }
    }
}
