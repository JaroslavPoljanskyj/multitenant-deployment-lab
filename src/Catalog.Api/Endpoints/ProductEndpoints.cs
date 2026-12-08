using Catalog.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Catalog.Api.Domain;

namespace Catalog.Api.Endpoints
{
    public static class ProductEndpoints
    {
        public static void MapProductEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapGet("/products", async (CatalogDbContext db) =>
            {
                var products = await db.Products.ToListAsync();
                return Results.Ok(products);
            }).RequireAuthorization();

            app.MapGet("/products/{id}", async (CatalogDbContext db, Guid id) =>
            {
                var product = await db.Products.FindAsync(id);
                if (product == null)
                {
                    return Results.NotFound();
                }
                return Results.Ok(product);
            }).RequireAuthorization();

            app.MapPost("/products", async (CatalogDbContext db, Product product, HttpContext httpContext) =>
            {
                var tenantId = httpContext.User.FindFirst("tenant_id")?.Value;
                if (tenantId == null)
                {
                    return Results.Unauthorized();
                }
                Guid tenantGuid = Guid.Parse(tenantId);
                product.TenantId = tenantGuid;

                db.Products.Add(product);
                await db.SaveChangesAsync();
                return Results.Created($"/products/{product.Id}", product);
            }).RequireAuthorization();
        }
    }
}
