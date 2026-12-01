using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddSalesReturnInformedTaxDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TaxDocumentIssueDate",
                table: "SALES_INVOICES",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TaxDocumentIssuedByThirdParty",
                table: "SALES_INVOICES",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TaxDocumentIssueDate",
                table: "SALES_INVOICES");

            migrationBuilder.DropColumn(
                name: "TaxDocumentIssuedByThirdParty",
                table: "SALES_INVOICES");
        }
    }
}
