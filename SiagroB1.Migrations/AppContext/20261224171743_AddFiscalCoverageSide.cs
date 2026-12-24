using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddFiscalCoverageSide : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey_DeliveryItemKey_SalesContractKey_ShipmentLoadKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.AlterColumn<Guid>(
                name: "SalesContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AlterColumn<Guid>(
                name: "DeliveryItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<int>(
                name: "Side",
                table: "FISCAL_COVERAGE_LINKS",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey_DeliveryItemKey_SalesContractKey_ShipmentLoadKey",
                table: "FISCAL_COVERAGE_LINKS",
                columns: new[] { "SalesInvoiceItemKey", "DeliveryItemKey", "SalesContractKey", "ShipmentLoadKey" },
                unique: true,
                filter: "[Status] <> 2 AND [Origin] = 0 AND [Side] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey_DeliveryItemKey_SalesContractKey_ShipmentLoadKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropColumn(
                name: "Side",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.AlterColumn<Guid>(
                name: "SalesContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "DeliveryItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey_DeliveryItemKey_SalesContractKey_ShipmentLoadKey",
                table: "FISCAL_COVERAGE_LINKS",
                columns: new[] { "SalesInvoiceItemKey", "DeliveryItemKey", "SalesContractKey", "ShipmentLoadKey" },
                unique: true,
                filter: "[Status] <> 2 AND [Origin] = 0");
        }
    }
}
