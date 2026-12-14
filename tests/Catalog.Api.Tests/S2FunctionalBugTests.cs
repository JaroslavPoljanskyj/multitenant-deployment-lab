using Catalog.Api.Domain;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Catalog.Api.Tests
{
    public class S2FunctionalBugTests : IClassFixture<CatalogApiFactory>
    {
        private readonly CatalogApiFactory _factory;

        public S2FunctionalBugTests(CatalogApiFactory factory)
        {
            _factory = factory;
        }

        private static bool MatchesBugCondition(Guid productId) =>
            productId.ToByteArray()[15] % 5 == 0;

        private async Task<Product> CreateProductAsync(HttpClient client, Guid tenantId, string name)
        {
            var response = await client.PostAsJsonAsync("/products", new
            {
                tenantId,
                name,
                price = 10m
            });
            return (await response.Content.ReadFromJsonAsync<Product>())!;
        }

        [Fact]
        public async Task GetProductById_ReturnsServerError_OnlyForProductsMatchingTheBugCondition()
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                CatalogApiFactory.CreateTokenForTenant(CatalogApiFactory.TenantA));

            Guid? buggyProductId = null;
            Guid? healthyProductId = null;

            for (var i = 0; i < 50 && (buggyProductId == null || healthyProductId == null); i++)
            {
                var product = await CreateProductAsync(client, CatalogApiFactory.TenantA, $"S2 test produkt {i}");

                if (MatchesBugCondition(product.Id))
                {
                    buggyProductId ??= product.Id;
                }
                else
                {
                    healthyProductId ??= product.Id;
                }
            }

            Assert.NotNull(buggyProductId);
            Assert.NotNull(healthyProductId);

            var buggyResponse = await client.GetAsync($"/products/{buggyProductId}");
            Assert.Equal(HttpStatusCode.InternalServerError, buggyResponse.StatusCode);

            var healthyResponse = await client.GetAsync($"/products/{healthyProductId}");
            Assert.Equal(HttpStatusCode.OK, healthyResponse.StatusCode);
        }

        [Fact]
        public async Task GetProducts_ListStillIncludesBuggyProduct()
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                CatalogApiFactory.CreateTokenForTenant(CatalogApiFactory.TenantB));

            Guid? buggyProductId = null;
            for (var i = 0; i < 50 && buggyProductId == null; i++)
            {
                var product = await CreateProductAsync(client, CatalogApiFactory.TenantB, $"S2 list test produkt {i}");
                if (MatchesBugCondition(product.Id))
                {
                    buggyProductId = product.Id;
                }
            }

            Assert.NotNull(buggyProductId);

            var listResponse = await client.GetAsync("/products");
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);

            var products = await listResponse.Content.ReadFromJsonAsync<List<Product>>();
            Assert.Contains(products!, p => p.Id == buggyProductId);
        }
    }
}
