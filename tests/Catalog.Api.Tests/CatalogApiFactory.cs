using Catalog.Api.Domain;
using Catalog.Api.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Testcontainers.PostgreSql;

namespace Catalog.Api.Tests
{
    public class CatalogApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
    {
        public const string TestSigningKey = "integration-test-signing-key-not-a-real-secret";

        public static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");

        public Guid ProductAId { get; private set; }
        public Guid ProductBId { get; private set; }

        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16")
            .WithDatabase("CatalogDb")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();

        private string AppConnectionString =>
            $"Host={_postgres.Hostname};Port={_postgres.GetMappedPublicPort(5432)};Database=CatalogDb;Username=catalog_api;Password=catalogDb";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:CatalogDb"] = AppConnectionString,
                    ["Jwt:SigningKey"] = TestSigningKey
                });
            });
        }

        public CatalogDbContext CreateAppDbContext()
        {
            var optionsBuilder = new DbContextOptionsBuilder<CatalogDbContext>();
            optionsBuilder.UseNpgsql(AppConnectionString);
            return new CatalogDbContext(optionsBuilder.Options);
        }

        public async Task InitializeAsync()
        {
            await _postgres.StartAsync();

            var optionsBuilder = new DbContextOptionsBuilder<CatalogDbContext>();
            optionsBuilder.UseNpgsql(_postgres.GetConnectionString());

            await using var context = new CatalogDbContext(optionsBuilder.Options);
            await context.Database.MigrateAsync();

            var productA = new Product { TenantId = TenantA, Name = "Produkt tenanta A", Price = 100m };
            var productB = new Product { TenantId = TenantB, Name = "Produkt tenanta B", Price = 200m };
            context.Products.AddRange(productA, productB);
            await context.SaveChangesAsync();

            ProductAId = productA.Id;
            ProductBId = productB.Id;
        }

        public new async Task DisposeAsync()
        {
            await base.DisposeAsync();
            await _postgres.DisposeAsync();
        }

        public static string CreateTokenForTenant(Guid tenantId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var claims = new[] { new Claim("tenant_id", tenantId.ToString()) };

            var token = new JwtSecurityToken(
                claims: claims,
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
