using Catalog.Api.Domain;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace Catalog.Api.Tests
{
    public class ProductIsolationTests : IClassFixture<CatalogApiFactory>
    {
        private readonly CatalogApiFactory _factory;

        public ProductIsolationTests(CatalogApiFactory factory)
        {
            _factory = factory;
        }

        [Fact]
        public async Task GetProducts_ReturnsOnlyOwnTenantsProducts()
        {
            var client = _factory.CreateClient();

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                CatalogApiFactory.CreateTokenForTenant(CatalogApiFactory.TenantA));

            var products = await client.GetFromJsonAsync<List<Product>>("/products");
            Assert.Single(products!);
        }


        [Fact]
        public async Task GetProductById_ReturnsNotFound_ForOtherTenantsProduct()
        {
            var client = _factory.CreateClient();
                
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                CatalogApiFactory.CreateTokenForTenant(CatalogApiFactory.TenantA));

            var response = await client.GetAsync("/products/" + _factory.ProductBId);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        [Fact]
        public async Task CreateProduct_RejectsWriteWithForeignTenantId()
        {
            await using var db = _factory.CreateAppDbContext();

            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('app.tenant_id', {CatalogApiFactory.TenantA.ToString()}, true)");

            var product = new Product { TenantId = CatalogApiFactory.TenantB, Name = "Pokus o podvod", Price = 1m };
            db.Products.Add(product);

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        [Fact]
        public async Task GetProducts_ReturnsNothing_WhenTenantNotSet()
        {
            await using var db = _factory.CreateAppDbContext();
            var products = await db.Products.ToListAsync();
            Assert.Empty(products);
        }

    }
}
