using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Catalog.Api.Migrations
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
                    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'catalog_api') THEN
                        CREATE ROLE catalog_api WITH LOGIN PASSWORD 'catalogDb';
                    END IF;
                END
                $$;
            ");

            migrationBuilder.Sql(@"GRANT SELECT, INSERT ON TABLE ""Products"" TO catalog_api;");

            migrationBuilder.Sql(@"ALTER TABLE ""Products"" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(@"ALTER TABLE ""Products"" FORCE ROW LEVEL SECURITY;");

            migrationBuilder.Sql(@"DROP POLICY IF EXISTS products_tenant_isolation ON ""Products"";");
            migrationBuilder.Sql(@"
                CREATE POLICY products_tenant_isolation ON ""Products""
                    USING (""TenantId"" = current_setting('app.tenant_id', true)::uuid)
                    WITH CHECK (""TenantId"" = current_setting('app.tenant_id', true)::uuid);
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP POLICY IF EXISTS products_tenant_isolation ON ""Products"";");
            migrationBuilder.Sql(@"ALTER TABLE ""Products"" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
