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
            // Idempotente como a permissão (M6 da revisão final; mesmo padrão de AddMarketPositionMenu): o item de menu só
            // entra se não existe; a linha de papel só entra se o papel e o item existem e o ADMIN ainda não tem o item.
            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM MENU_ITEMS WHERE [Key] = 'salesFiscalAdjustments')
                    INSERT INTO MENU_ITEMS ([Key], Title, Icon, Enabled, Expanded, [Order], ParentKey, StandaloneOnly)
                    VALUES ('salesFiscalAdjustments', 'Ajustes fiscais de venda', 'sap-icon://folder-blank', 1, 0, 17, 'sales', 0);
                """);

            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM ROLES WHERE Code = 'ADMIN')
                   AND EXISTS (SELECT 1 FROM MENU_ITEMS WHERE [Key] = 'salesFiscalAdjustments')
                   AND NOT EXISTS (SELECT 1 FROM ROLE_MENUS WHERE Id = 'D626104A-4E93-4305-B6C9-94D0BA11AA50')
                   AND NOT EXISTS (SELECT 1 FROM ROLE_MENUS WHERE RoleCode = 'ADMIN' AND MenuItemKey = 'salesFiscalAdjustments')
                    INSERT INTO ROLE_MENUS (Id, RoleCode, MenuItemKey)
                    VALUES ('D626104A-4E93-4305-B6C9-94D0BA11AA50', 'ADMIN', 'salesFiscalAdjustments');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ROLE_MENUS primeiro: tem FK para MENU_ITEMS. Por item, não pelo Id fixo: com o item já cadastrado à mão, a
            // linha do ADMIN (ou de outro papel) pode ter outro Id, e sobraria segurando a FK do DELETE do item.
            migrationBuilder.Sql("DELETE FROM ROLE_MENUS WHERE MenuItemKey = 'salesFiscalAdjustments';");
            migrationBuilder.Sql("DELETE FROM MENU_ITEMS WHERE [Key] = 'salesFiscalAdjustments';");
            migrationBuilder.Sql("DELETE FROM ROLE_PERMISSIONS WHERE PermissionCode = 'FISCAL_ADJUSTMENT_MANAGE';");
            migrationBuilder.Sql("DELETE FROM PERMISSIONS WHERE Code = 'FISCAL_ADJUSTMENT_MANAGE';");
        }
    }
}
