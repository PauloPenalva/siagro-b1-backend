using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <inheritdoc />
    public partial class AddLegacyNfeHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LEGACY_NFES",
                columns: table => new
                {
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IssuerTaxId = table.Column<string>(type: "VARCHAR(14)", nullable: false),
                    IssuerName = table.Column<string>(type: "VARCHAR(200)", nullable: false),
                    BranchCode = table.Column<string>(type: "VARCHAR(20)", nullable: true),
                    Number = table.Column<int>(type: "int", nullable: false),
                    Series = table.Column<int>(type: "int", nullable: false),
                    IssueDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    AccessKey = table.Column<string>(type: "VARCHAR(44)", nullable: false),
                    Protocol = table.Column<string>(type: "VARCHAR(20)", nullable: true),
                    Status = table.Column<int>(type: "int", nullable: false),
                    RecipientName = table.Column<string>(type: "VARCHAR(200)", nullable: true),
                    RecipientTaxId = table.Column<string>(type: "VARCHAR(14)", nullable: true),
                    UsageName = table.Column<string>(type: "VARCHAR(200)", nullable: true),
                    TotalAmount = table.Column<decimal>(type: "DECIMAL(18,2)", nullable: false),
                    AdditionalInfo = table.Column<string>(type: "VARCHAR(2000)", nullable: true),
                    Xml = table.Column<string>(type: "NVARCHAR(MAX)", nullable: true),
                    RowId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    ApprovedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ApprovedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    CanceledAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CanceledBy = table.Column<string>(type: "VARCHAR(100)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LEGACY_NFES", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "LEGACY_NFE_EVENTS",
                columns: table => new
                {
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LegacyNfeKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Type = table.Column<int>(type: "int", nullable: false),
                    Sequence = table.Column<int>(type: "int", nullable: false),
                    EventDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Description = table.Column<string>(type: "VARCHAR(1000)", nullable: true),
                    Xml = table.Column<string>(type: "NVARCHAR(MAX)", nullable: true),
                    RowId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    ApprovedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ApprovedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    CanceledAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CanceledBy = table.Column<string>(type: "VARCHAR(100)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LEGACY_NFE_EVENTS", x => x.Key);
                    table.ForeignKey(
                        name: "FK_LEGACY_NFE_EVENTS_LEGACY_NFES_LegacyNfeKey",
                        column: x => x.LegacyNfeKey,
                        principalTable: "LEGACY_NFES",
                        principalColumn: "Key");
                });

            migrationBuilder.CreateTable(
                name: "LEGACY_NFE_ITEMS",
                columns: table => new
                {
                    Key = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LegacyNfeKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LineNumber = table.Column<int>(type: "int", nullable: false),
                    ItemCode = table.Column<string>(type: "VARCHAR(60)", nullable: true),
                    Description = table.Column<string>(type: "VARCHAR(500)", nullable: false),
                    Cfop = table.Column<string>(type: "VARCHAR(4)", nullable: true),
                    Cst = table.Column<string>(type: "VARCHAR(4)", nullable: true),
                    Quantity = table.Column<decimal>(type: "DECIMAL(18,4)", nullable: false),
                    UnitPrice = table.Column<decimal>(type: "DECIMAL(18,4)", nullable: false),
                    TotalAmount = table.Column<decimal>(type: "DECIMAL(18,2)", nullable: false),
                    Unit = table.Column<string>(type: "VARCHAR(10)", nullable: true),
                    RowId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    ApprovedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ApprovedBy = table.Column<string>(type: "VARCHAR(100)", nullable: true),
                    CanceledAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CanceledBy = table.Column<string>(type: "VARCHAR(100)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LEGACY_NFE_ITEMS", x => x.Key);
                    table.ForeignKey(
                        name: "FK_LEGACY_NFE_ITEMS_LEGACY_NFES_LegacyNfeKey",
                        column: x => x.LegacyNfeKey,
                        principalTable: "LEGACY_NFES",
                        principalColumn: "Key");
                });

            migrationBuilder.CreateIndex(
                name: "IX_LEGACY_NFE_EVENTS_LegacyNfeKey",
                table: "LEGACY_NFE_EVENTS",
                column: "LegacyNfeKey");

            migrationBuilder.CreateIndex(
                name: "IX_LEGACY_NFE_ITEMS_LegacyNfeKey",
                table: "LEGACY_NFE_ITEMS",
                column: "LegacyNfeKey");

            migrationBuilder.CreateIndex(
                name: "IX_LEGACY_NFES_AccessKey",
                table: "LEGACY_NFES",
                column: "AccessKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LEGACY_NFES_IssuerTaxId_IssueDate",
                table: "LEGACY_NFES",
                columns: new[] { "IssuerTaxId", "IssueDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LEGACY_NFE_EVENTS");

            migrationBuilder.DropTable(
                name: "LEGACY_NFE_ITEMS");

            migrationBuilder.DropTable(
                name: "LEGACY_NFES");
        }
    }
}
