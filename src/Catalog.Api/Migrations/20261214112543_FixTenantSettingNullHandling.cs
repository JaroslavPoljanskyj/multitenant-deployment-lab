using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catalog.Api.Migrations
{
    /// <inheritdoc />
    public partial class FixTenantSettingNullHandling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP POLICY IF EXISTS products_tenant_isolation ON ""Products"";");
            migrationBuilder.Sql(@"
                CREATE POLICY products_tenant_isolation ON ""Products""
                    USING (""TenantId"" = nullif(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (""TenantId"" = nullif(current_setting('app.tenant_id', true), '')::uuid);
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP POLICY IF EXISTS products_tenant_isolation ON ""Products"";");
            migrationBuilder.Sql(@"
                CREATE POLICY products_tenant_isolation ON ""Products""
                    USING (""TenantId"" = current_setting('app.tenant_id', true)::uuid)
                    WITH CHECK (""TenantId"" = current_setting('app.tenant_id', true)::uuid);
            ");
        }
    }
}
