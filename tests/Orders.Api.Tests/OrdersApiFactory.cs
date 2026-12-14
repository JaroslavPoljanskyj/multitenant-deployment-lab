using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Orders.Api.Infrastructure;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Testcontainers.PostgreSql;

namespace Orders.Api.Tests
{
    public class OrdersApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
    {
        public const string TestSigningKey = "integration-test-signing-key-not-a-real-secret";

        public static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");

        private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16")
            .WithDatabase("OrdersDb")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();

        private string AppConnectionString =>
            $"Host={_postgres.Hostname};Port={_postgres.GetMappedPublicPort(5432)};Database=OrdersDb;Username=orders_api;Password=ordersDb";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:OrdersDb"] = AppConnectionString,
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["CatalogApi:BaseUrl"] = "http://fake-catalog"
                });
            });

            builder.ConfigureServices(services =>
            {
                services.AddHttpClient<CatalogApiClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => new FakeCatalogHttpHandler());
            });
        }

        public OrdersDbContext CreateAppDbContext()
        {
            var optionsBuilder = new DbContextOptionsBuilder<OrdersDbContext>();
            optionsBuilder.UseNpgsql(AppConnectionString);
            return new OrdersDbContext(optionsBuilder.Options);
        }

        public async Task InitializeAsync()
        {
            await _postgres.StartAsync();

            var optionsBuilder = new DbContextOptionsBuilder<OrdersDbContext>();
            optionsBuilder.UseNpgsql(_postgres.GetConnectionString());

            await using var context = new OrdersDbContext(optionsBuilder.Options);
            await context.Database.MigrateAsync();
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
