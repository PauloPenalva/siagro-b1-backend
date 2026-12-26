using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.CommonContext
{
    /// <inheritdoc />
    public partial class AddSapReceivedDfesMenu : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Caixa "NF-e recebidas" do SAPB1 (GAC-1226 A2). A Key PRECISA ser igual ao name da rota no manifest.json do
            // frontend. Order 18: 1 a 17 estão ocupados em "purchases". StandaloneOnly = 0: quem a esconde fora do SAPB1
            // é a lista fixa do MenuService. Idempotente: o item só entra se não existe e o pai "purchases" existe.
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM MENU_ITEMS WHERE [Key] = 'purchases')
                   AND NOT EXISTS (SELECT 1 FROM MENU_ITEMS WHERE [Key] = 'sapReceivedDfes')
                    INSERT INTO MENU_ITEMS ([Key], Title, Icon, Enabled, Expanded, [Order], ParentKey, StandaloneOnly)
                    VALUES ('sapReceivedDfes', 'NF-e recebidas', 'sap-icon://folder-blank', 1, 0, 18, 'purchases', 0);
                """);

            // A linha de papel só entra se o papel e o item existem e o ADMIN ainda não tem o item.
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM ROLES WHERE Code = 'ADMIN')
                   AND EXISTS (SELECT 1 FROM MENU_ITEMS WHERE [Key] = 'sapReceivedDfes')
                   AND NOT EXISTS (SELECT 1 FROM ROLE_MENUS WHERE Id = '2BDB7579-F9A3-4777-B0C5-8E4D8F63FB85')
                   AND NOT EXISTS (SELECT 1 FROM ROLE_MENUS WHERE RoleCode = 'ADMIN' AND MenuItemKey = 'sapReceivedDfes')
                    INSERT INTO ROLE_MENUS (Id, RoleCode, MenuItemKey)
                    VALUES ('2BDB7579-F9A3-4777-B0C5-8E4D8F63FB85', 'ADMIN', 'sapReceivedDfes');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // ROLE_MENUS primeiro (FK para MENU_ITEMS), por item: a linha de outro papel também seguraria o DELETE.
            migrationBuilder.Sql("DELETE FROM ROLE_MENUS WHERE MenuItemKey = 'sapReceivedDfes';");
            migrationBuilder.Sql("DELETE FROM MENU_ITEMS WHERE [Key] = 'sapReceivedDfes';");
        }
    }
}
