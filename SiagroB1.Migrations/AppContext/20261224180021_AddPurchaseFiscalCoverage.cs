using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddPurchaseFiscalCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PurchaseCoverageEnabled",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "PurchaseCoverageStartDate",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PurchaseInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "StorageTransactionKey",
                table: "FISCAL_COVERAGE_LINKS",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PURCHASE_COVERAGE_PLANS",
                columns: table => new
                {
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseInvoiceItemKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PurchaseContractKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StorageTransactionKey = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Quantity = table.Column<decimal>(type: "DECIMAL(18,3)", nullable: false),
                    Amount = table.Column<decimal>(type: "DECIMAL(18,2)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PURCHASE_COVERAGE_PLANS", x => x.Key);
                    table.ForeignKey(
                        name: "FK_PURCHASE_COVERAGE_PLANS_PURCHASE_CONTRACTS_PurchaseContractKey",
                        column: x => x.PurchaseContractKey,
                        principalTable: "PURCHASE_CONTRACTS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PURCHASE_COVERAGE_PLANS_PURCHASE_INVOICES_ITEMS_PurchaseInvoiceItemKey",
                        column: x => x.PurchaseInvoiceItemKey,
                        principalTable: "PURCHASE_INVOICES_ITEMS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PURCHASE_COVERAGE_PLANS_STORAGE_TRANSACTIONS_StorageTransactionKey",
                        column: x => x.StorageTransactionKey,
                        principalTable: "STORAGE_TRANSACTIONS",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "PurchaseContractKey");

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_PurchaseInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "PurchaseInvoiceItemKey");

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_PurchaseInvoiceItemKey_StorageTransactionKey_PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                columns: new[] { "PurchaseInvoiceItemKey", "StorageTransactionKey", "PurchaseContractKey" },
                unique: true,
                filter: "[Side] = 1 AND [Status] <> 2 AND [Origin] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_StorageTransactionKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "StorageTransactionKey");

            migrationBuilder.AddCheckConstraint(
                name: "CK_FISCAL_COVERAGE_LINKS_Side",
                table: "FISCAL_COVERAGE_LINKS",
                sql: "([Side] = 0 AND [SalesContractKey] IS NOT NULL AND [DeliveryItemKey] IS NOT NULL AND [PurchaseInvoiceItemKey] IS NULL AND [PurchaseContractKey] IS NULL AND [StorageTransactionKey] IS NULL) OR ([Side] = 1 AND [PurchaseInvoiceItemKey] IS NOT NULL AND [PurchaseContractKey] IS NOT NULL AND [SalesInvoiceItemKey] IS NULL AND [SalesContractKey] IS NULL AND [DeliveryItemKey] IS NULL AND [ShipmentLoadKey] IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_PURCHASE_COVERAGE_PLANS_PurchaseContractKey",
                table: "PURCHASE_COVERAGE_PLANS",
                column: "PurchaseContractKey");

            migrationBuilder.CreateIndex(
                name: "IX_PURCHASE_COVERAGE_PLANS_PurchaseInvoiceItemKey_PurchaseContractKey_StorageTransactionKey",
                table: "PURCHASE_COVERAGE_PLANS",
                columns: new[] { "PurchaseInvoiceItemKey", "PurchaseContractKey", "StorageTransactionKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PURCHASE_COVERAGE_PLANS_StorageTransactionKey",
                table: "PURCHASE_COVERAGE_PLANS",
                column: "StorageTransactionKey");

            migrationBuilder.AddForeignKey(
                name: "FK_FISCAL_COVERAGE_LINKS_PURCHASE_CONTRACTS_PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "PurchaseContractKey",
                principalTable: "PURCHASE_CONTRACTS",
                principalColumn: "Key",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_FISCAL_COVERAGE_LINKS_PURCHASE_INVOICES_ITEMS_PurchaseInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "PurchaseInvoiceItemKey",
                principalTable: "PURCHASE_INVOICES_ITEMS",
                principalColumn: "Key",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_FISCAL_COVERAGE_LINKS_STORAGE_TRANSACTIONS_StorageTransactionKey",
                table: "FISCAL_COVERAGE_LINKS",
                column: "StorageTransactionKey",
                principalTable: "STORAGE_TRANSACTIONS",
                principalColumn: "Key",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_FISCAL_COVERAGE_LINKS_PURCHASE_CONTRACTS_PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropForeignKey(
                name: "FK_FISCAL_COVERAGE_LINKS_PURCHASE_INVOICES_ITEMS_PurchaseInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropForeignKey(
                name: "FK_FISCAL_COVERAGE_LINKS_STORAGE_TRANSACTIONS_StorageTransactionKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropTable(
                name: "PURCHASE_COVERAGE_PLANS");

            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_PurchaseInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_PurchaseInvoiceItemKey_StorageTransactionKey_PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropIndex(
                name: "IX_FISCAL_COVERAGE_LINKS_StorageTransactionKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropCheckConstraint(
                name: "CK_FISCAL_COVERAGE_LINKS_Side",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropColumn(
                name: "PurchaseCoverageEnabled",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "PurchaseCoverageStartDate",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "PurchaseContractKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropColumn(
                name: "PurchaseInvoiceItemKey",
                table: "FISCAL_COVERAGE_LINKS");

            migrationBuilder.DropColumn(
                name: "StorageTransactionKey",
                table: "FISCAL_COVERAGE_LINKS");
        }
    }
}
