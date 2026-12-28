using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddPurchaseFutureDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FutureDeliveryMotherUsageCode",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FutureDeliveryRemittanceUsageCode",
                table: "SAP_INTEGRATION_SETTINGS",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FutureDeliveryRole",
                table: "RECEIVED_DFES",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "FutureDeliveryClosedAt",
                table: "PURCHASE_INVOICES",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FutureDeliveryClosedBy",
                table: "PURCHASE_INVOICES",
                type: "VARCHAR(100)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FutureDeliveryClosedReason",
                table: "PURCHASE_INVOICES",
                type: "VARCHAR(500)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FutureDeliveryRole",
                table: "PURCHASE_INVOICES",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FutureDeliveryMotherUsageCode",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "FutureDeliveryRemittanceUsageCode",
                table: "SAP_INTEGRATION_SETTINGS");

            migrationBuilder.DropColumn(
                name: "FutureDeliveryRole",
                table: "RECEIVED_DFES");

            migrationBuilder.DropColumn(
                name: "FutureDeliveryClosedAt",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "FutureDeliveryClosedBy",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "FutureDeliveryClosedReason",
                table: "PURCHASE_INVOICES");

            migrationBuilder.DropColumn(
                name: "FutureDeliveryRole",
                table: "PURCHASE_INVOICES");
        }
    }
}
