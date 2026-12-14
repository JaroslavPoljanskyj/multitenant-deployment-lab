using Microsoft.EntityFrameworkCore;
using Orders.Api.Domain;
using Orders.Api.Endpoints;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Orders.Api.Tests
{
    public class OrderTests : IClassFixture<OrdersApiFactory>
    {
        private readonly OrdersApiFactory _factory;

        public OrderTests(OrdersApiFactory factory)
        {
            _factory = factory;
        }

        private HttpClient CreateClientForTenant(Guid tenantId)
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                OrdersApiFactory.CreateTokenForTenant(tenantId));
            return client;
        }

        [Fact]
        public async Task CreateOrder_WithValidCatalogPrice_Succeeds()
        {
            var client = CreateClientForTenant(OrdersApiFactory.TenantA);

            var response = await client.PostAsJsonAsync("/orders",
                new CreateOrderRequest(FakeCatalogHttpHandler.ValidProductId));

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var order = await response.Content.ReadFromJsonAsync<Order>();
            Assert.Equal(FakeCatalogHttpHandler.ValidProductPrice, order!.Price);
        }

        [Fact]
        public async Task CreateOrder_WhenCatalogReturnsZeroPrice_RejectsAndDoesNotSave()
        {
            var client = CreateClientForTenant(OrdersApiFactory.TenantA);

            var response = await client.PostAsJsonAsync("/orders",
                new CreateOrderRequest(FakeCatalogHttpHandler.ZeroPriceProductId));

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

            await using var db = _factory.CreateAppDbContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('app.tenant_id', {OrdersApiFactory.TenantA.ToString()}, true)");

            var saved = await db.Orders.AnyAsync(o => o.ProductId == FakeCatalogHttpHandler.ZeroPriceProductId);
            Assert.False(saved);
        }

        [Fact]
        public async Task CreateOrder_WhenCatalogUnavailable_RejectsAndDoesNotSave()
        {
            var client = CreateClientForTenant(OrdersApiFactory.TenantA);

            var response = await client.PostAsJsonAsync("/orders",
                new CreateOrderRequest(FakeCatalogHttpHandler.CatalogDownProductId));

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

            await using var db = _factory.CreateAppDbContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('app.tenant_id', {OrdersApiFactory.TenantA.ToString()}, true)");

            var saved = await db.Orders.AnyAsync(o => o.ProductId == FakeCatalogHttpHandler.CatalogDownProductId);
            Assert.False(saved);
        }

        [Fact]
        public async Task GetOrders_ReturnsOnlyOwnTenantsOrders()
        {
            var clientA = CreateClientForTenant(OrdersApiFactory.TenantA);
            var clientB = CreateClientForTenant(OrdersApiFactory.TenantB);

            var createdA = await (await clientA.PostAsJsonAsync("/orders",
                new CreateOrderRequest(FakeCatalogHttpHandler.ValidProductId))).Content.ReadFromJsonAsync<Order>();
            var createdB = await (await clientB.PostAsJsonAsync("/orders",
                new CreateOrderRequest(FakeCatalogHttpHandler.ValidProductId))).Content.ReadFromJsonAsync<Order>();

            var ordersForA = await clientA.GetFromJsonAsync<List<Order>>("/orders");

            Assert.Contains(ordersForA!, o => o.Id == createdA!.Id);
            Assert.DoesNotContain(ordersForA!, o => o.Id == createdB!.Id);
        }

        [Fact]
        public async Task GetOrderById_ReturnsNotFound_ForOtherTenantsOrder()
        {
            var clientB = CreateClientForTenant(OrdersApiFactory.TenantB);
            var createdB = await (await clientB.PostAsJsonAsync("/orders",
                new CreateOrderRequest(FakeCatalogHttpHandler.ValidProductId))).Content.ReadFromJsonAsync<Order>();

            var clientA = CreateClientForTenant(OrdersApiFactory.TenantA);
            var response = await clientA.GetAsync("/orders/" + createdB!.Id);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        [Fact]
        public async Task CreateOrder_RejectsWriteWithForeignTenantId()
        {
            await using var db = _factory.CreateAppDbContext();

            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('app.tenant_id', {OrdersApiFactory.TenantA.ToString()}, true)");

            var order = new Order { TenantId = OrdersApiFactory.TenantB, ProductId = Guid.NewGuid(), Price = 1m };
            db.Orders.Add(order);

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        [Fact]
        public async Task GetOrders_ReturnsNothing_WhenTenantNotSet()
        {
            await using var db = _factory.CreateAppDbContext();
            var orders = await db.Orders.ToListAsync();
            Assert.Empty(orders);
        }
    }
}
