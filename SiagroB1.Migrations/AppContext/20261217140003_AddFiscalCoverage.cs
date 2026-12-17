using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddFiscalCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FiscalAlert",
                table: "SHIPMENT_LOADS",
                type: "NVARCHAR(500)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FiscalAlertAt",
                table: "SHIPMENT_LOADS",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "InvoiceExcessQuantity",
                table: "SHIPMENT_LOADS",
                type: "DECIMAL(18,3)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "AdvanceBillingEnabled",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "CoverageRequireSameItem",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CoverageToleranceAmount",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "DECIMAL(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "CoverageToleranceQuantity",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "DECIMAL(18,3)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "FiscalCoverageEnabled",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "FiscalCoverageStartDate",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NfeCancellationDeadlineHours",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "int",
                nullable: false,
                defaultValue: 24);

            migrationBuilder.AddColumn<string>(
                name: "NfeCancellationWarningText",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "NVARCHAR(1000)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FiscalKeyVerifiedAt",
                table: "SALES_INVOICES",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAdvanceBilling",
                table: "SALES_INVOICES",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "SapNoteCancelledAt",
                table: "SALES_INVOICES",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NfeCancellationDeadlineHours",
                table: "BRANCHS",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FISCAL_COVERAGE_LINKS",
                columns: table => new
                {
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesInvoiceItemKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SalesContractKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeliveryItemKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ShipmentLoadKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Quantity = table.Column<decimal>(type: "DECIMAL(18,3)", nullable: false),
                    Amount = table.Column<decimal>(type: "DECIMAL(18,2)", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Origin = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: false),
                    ReversedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReversedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    ReversalReason = table.Column<string>(type: "NVARCHAR(500)", nullable: true),
                    ReversedManually = table.Column<bool>(type: "bit", nullable: false),
                    ReplacesLinkKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FISCAL_COVERAGE_LINKS", x => x.Key);
                    table.ForeignKey(
                        name: "FK_FISCAL_COVERAGE_LINKS_SALES_CONTRACTS_SalesContractKey",
                        column: x => x.SalesContractKey,
                        principalTable: "SALES_CONTRACTS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FISCAL_COVERAGE_LINKS_SALES_INVOICES_ITEMS_DeliveryItemKey",
                        column: x => x.DeliveryItemKey,
                        principalTable: "SALES_INVOICES_ITEMS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FISCAL_COVERAGE_LINKS_SALES_INVOICES_ITEMS_SalesInvoiceItemKey",
                        column: x => x.SalesInvoiceItemKey,
                        principalTable: "SALES_INVOICES_ITEMS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FISCAL_COVERAGE_LINKS_SHIPMENT_LOADS_ShipmentLoadKey",
                        column: x => x.ShipmentLoadKey,
                        principalTable: "SHIPMENT_LOADS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_DeliveryItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "DeliveryItemKey");

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "SalesContractKey");

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_SalesInvoiceItemKey_DeliveryItemKey_SalesContractKey_ShipmentLoadKey",
                table: "FISCAL_COVERAGE_LINKS",
                columns: new[] { "SalesInvoiceItemKey", "DeliveryItemKey", "SalesContractKey", "ShipmentLoadKey" },
                unique: true,
                filter: "[Status] <> 2 AND [Origin] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_ShipmentLoadKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "ShipmentLoadKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropColumn(
                name: "FiscalAlert",
                table: "SHIPMENT_LOADS");

            migrationBuilder.DropColumn(
                name: "FiscalAlertAt",
                table: "SHIPMENT_LOADS");

            migrationBuilder.DropColumn(
                name: "InvoiceExcessQuantity",
                table: "SHIPMENT_LOADS");

            migrationBuilder.DropColumn(
                name: "AdvanceBillingEnabled",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "CoverageRequireSameItem",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "CoverageToleranceAmount",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "CoverageToleranceQuantity",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "FiscalCoverageEnabled",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "FiscalCoverageStartDate",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "NfeCancellationDeadlineHours",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "NfeCancellationWarningText",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "FiscalKeyVerifiedAt",
                table: "SALES_INVOICES");

            migrationBuilder.DropColumn(
                name: "IsAdvanceBilling",
                table: "SALES_INVOICES");

            migrationBuilder.DropColumn(
                name: "SapNoteCancelledAt",
                table: "SALES_INVOICES");

            migrationBuilder.DropColumn(
                name: "NfeCancellationDeadlineHours",
                table: "BRANCHS");
        }
    }
}
