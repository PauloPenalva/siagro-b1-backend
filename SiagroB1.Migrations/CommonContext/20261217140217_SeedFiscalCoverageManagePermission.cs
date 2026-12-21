using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.CommonContext
{
    /// <inheritdoc />
    public partial class SeedFiscalCoverageManagePermission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Idempotente: o código pode já ter sido cadastrado à mão. O vínculo com ADMIN só nasce se o papel existir (FK).
            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM PERMISSIONS WHERE Code = 'FISCAL_COVERAGE_MANAGE')
                    INSERT INTO PERMISSIONS (Code, Description)
                    VALUES ('FISCAL_COVERAGE_MANAGE', 'Estornar e refazer vínculos da cobertura fiscal');
                IF EXISTS (SELECT 1 FROM ROLES WHERE Code = 'ADMIN')
                   AND NOT EXISTS (SELECT 1 FROM ROLE_PERMISSIONS WHERE RoleCode = 'ADMIN' AND PermissionCode = 'FISCAL_COVERAGE_MANAGE')
                    INSERT INTO ROLE_PERMISSIONS (Id, RoleCode, PermissionCode)
                    VALUES (NEWID(), 'ADMIN', 'FISCAL_COVERAGE_MANAGE');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM ROLE_PERMISSIONS WHERE PermissionCode = 'FISCAL_COVERAGE_MANAGE';");
            migrationBuilder.Sql("DELETE FROM PERMISSIONS WHERE Code = 'FISCAL_COVERAGE_MANAGE';");
        }
    }
}
