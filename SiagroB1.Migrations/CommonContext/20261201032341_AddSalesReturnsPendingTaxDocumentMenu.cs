using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.CommonContext
{
    /// <inheritdoc />
    public partial class AddSalesReturnsPendingTaxDocumentMenu : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A Key PRECISA ser igual ao name da rota no manifest.json do frontend
            // (App.controller.ts navega com navTo(item.getKey())). Sem ROLE_MENUS o item não aparece.
            // Relatório "Devoluções com nota pendente" (GAC-1226), nos dois modos. Order 28: a próxima livre em
            // Relatórios (a última, 27, veio de MoveFinancialReportsToReportsMenu); a migration não reordena itens
            // existentes e Order repetida deixaria a ordem entre os dois itens por conta do banco.
            migrationBuilder.InsertData(
                table: "MENU_ITEMS",
                columns: ["Key", "Title", "Icon", "Enabled", "Expanded", "Order", "ParentKey", "StandaloneOnly"],
                values: new object[] { "salesReturnsPendingTaxDocumentReport", "Devoluções com nota pendente", "sap-icon://folder-blank", true, false, 28, "reports", false });

            migrationBuilder.InsertData(
                table: "ROLE_MENUS",
                columns: ["Id", "RoleCode", "MenuItemKey"],
                values: new object[] { "F2713553-5170-4263-B5A1-3DC6D912A0F3", "ADMIN", "salesReturnsPendingTaxDocumentReport" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ROLE_MENUS primeiro: tem FK para MENU_ITEMS.
            migrationBuilder.DeleteData(table: "ROLE_MENUS", keyColumn: "Id", keyValue: "F2713553-5170-4263-B5A1-3DC6D912A0F3");
            migrationBuilder.DeleteData(table: "MENU_ITEMS", keyColumn: "Key", keyValue: "salesReturnsPendingTaxDocumentReport");
        }
    }
}
