using Catalog.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Catalog.Api.Domain;
using System.Text.Json.Serialization;

namespace Catalog.Api.Endpoints
{
    public static class ProductEndpoints
    {
        public static void MapProductEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapGet("/products", async (CatalogDbContext db) =>
            {
                var items = await db.Products.ToListAsync();
                return Results.Ok(items.Select(ToResponse));

            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();

            app.MapGet("/products/{id}", async (CatalogDbContext db, Guid id) =>
            {
                var product = await db.Products.FindAsync(id);
                if (product == null)
                {
                    return Results.NotFound();
                }
                return Results.Ok(ToResponse(product));

            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();

            app.MapPost("/products", async (CatalogDbContext db, Product product, HttpContext httpContext) =>
            {
                var tenantId = httpContext.User.FindFirst("tenant_id")?.Value;
                if (tenantId == null)
                {
                    return Results.Unauthorized();
                }
                product.TenantId = Guid.Parse(tenantId);

                db.Products.Add(product);
                await db.SaveChangesAsync();
                return Results.Created($"/products/{product.Id}", ToResponse(product));

            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();

            app.MapPut("/products/{id}/price", async (CatalogDbContext db, Guid id, UpdateProductPriceRequest request, CancellationToken cancellationToken) =>
            {
                var product = await db.Products.FindAsync(new object[] { id }, cancellationToken);
                if (product == null)
                {
                    return Results.NotFound();
                }

                product.Price = request.Price;
                await db.SaveChangesAsync(cancellationToken);

                return Results.Ok(new { product.Id, UnitPrice = product.Price });

            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();
        }

        private static ProductResponse ToResponse(Product product) =>
            new(product.Id, product.TenantId, product.Name, product.Price);
    }

    public record UpdateProductPriceRequest(decimal Price);

    public record ProductResponse(
        Guid Id,
        Guid TenantId,
        string Name,
        [property: JsonPropertyName("unitPrice")] decimal Price);
}
