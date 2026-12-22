using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.CommonContext
{
    /// <inheritdoc />
    public partial class SeedFiscalAdjustmentManagePermissionAndMenu : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Idempotente: o código pode já ter sido cadastrado à mão. O vínculo com ADMIN só nasce se o papel existir (FK).
            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM PERMISSIONS WHERE Code = 'FISCAL_ADJUSTMENT_MANAGE')
                    INSERT INTO PERMISSIONS (Code, Description)
                    VALUES ('FISCAL_ADJUSTMENT_MANAGE', 'Criar ajuste fiscal avulso, ratear depois e estornar');
                IF EXISTS (SELECT 1 FROM ROLES WHERE Code = 'ADMIN')
                   AND NOT EXISTS (SELECT 1 FROM ROLE_PERMISSIONS WHERE RoleCode = 'ADMIN' AND PermissionCode = 'FISCAL_ADJUSTMENT_MANAGE')
                    INSERT INTO ROLE_PERMISSIONS (Id, RoleCode, PermissionCode)
                    VALUES (NEWID(), 'ADMIN', 'FISCAL_ADJUSTMENT_MANAGE');
                """);

            // A Key PRECISA ser igual ao name da rota no manifest.json do frontend. Order 17: 1 a 15 estão ocupados em
            // "sales" e 16 é de transportDocuments (volta para cá no Down da migration do TMS).
            migrationBuilder.InsertData(
                table: "MENU_ITEMS",
                columns: ["Key", "Title", "Icon", "Enabled", "Expanded", "Order", "ParentKey", "StandaloneOnly"],
                values: new object[] { "salesFiscalAdjustments", "Ajustes fiscais de venda", "sap-icon://folder-blank", true, false, 17, "sales", false });

            migrationBuilder.InsertData(
                table: "ROLE_MENUS",
                columns: ["Id", "RoleCode", "MenuItemKey"],
                values: new object[] { "D626104A-4E93-4305-B6C9-94D0BA11AA50", "ADMIN", "salesFiscalAdjustments" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ROLE_MENUS primeiro: tem FK para MENU_ITEMS.
            migrationBuilder.DeleteData(table: "ROLE_MENUS", keyColumn: "Id", keyValue: "D626104A-4E93-4305-B6C9-94D0BA11AA50");
            migrationBuilder.DeleteData(table: "MENU_ITEMS", keyColumn: "Key", keyValue: "salesFiscalAdjustments");
            migrationBuilder.Sql("DELETE FROM ROLE_PERMISSIONS WHERE PermissionCode = 'FISCAL_ADJUSTMENT_MANAGE';");
            migrationBuilder.Sql("DELETE FROM PERMISSIONS WHERE Code = 'FISCAL_ADJUSTMENT_MANAGE';");
        }
    }
}
