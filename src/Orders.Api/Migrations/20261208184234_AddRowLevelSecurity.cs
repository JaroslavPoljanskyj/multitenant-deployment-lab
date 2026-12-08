using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orders.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddRowLevelSecurity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'orders_api') THEN
                        CREATE ROLE orders_api WITH LOGIN PASSWORD 'ordersDb';
                    END IF;
                END
                $$;
            ");

            migrationBuilder.Sql(@"GRANT SELECT, INSERT ON TABLE ""Orders"" TO orders_api;");

            migrationBuilder.Sql(@"ALTER TABLE ""Orders"" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(@"ALTER TABLE ""Orders"" FORCE ROW LEVEL SECURITY;");

            migrationBuilder.Sql(@"DROP POLICY IF EXISTS orders_tenant_isolation ON ""Orders"";");
            migrationBuilder.Sql(@"
                CREATE POLICY orders_tenant_isolation ON ""Orders""
                    USING (""TenantId"" = current_setting('app.tenant_id', true)::uuid)
                    WITH CHECK (""TenantId"" = current_setting('app.tenant_id', true)::uuid);
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP POLICY IF EXISTS orders_tenant_isolation ON ""Orders"";");
            migrationBuilder.Sql(@"ALTER TABLE ""Orders"" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
