using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orders.Api.Migrations
{
    /// <inheritdoc />
    public partial class FixTenantSettingNullHandling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP POLICY IF EXISTS orders_tenant_isolation ON ""Orders"";");
            migrationBuilder.Sql(@"
                CREATE POLICY orders_tenant_isolation ON ""Orders""
                    USING (""TenantId"" = nullif(current_setting('app.tenant_id', true), '')::uuid)
                    WITH CHECK (""TenantId"" = nullif(current_setting('app.tenant_id', true), '')::uuid);
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP POLICY IF EXISTS orders_tenant_isolation ON ""Orders"";");
            migrationBuilder.Sql(@"
                CREATE POLICY orders_tenant_isolation ON ""Orders""
                    USING (""TenantId"" = current_setting('app.tenant_id', true)::uuid)
                    WITH CHECK (""TenantId"" = current_setting('app.tenant_id', true)::uuid);
            ");
        }
    }
}
