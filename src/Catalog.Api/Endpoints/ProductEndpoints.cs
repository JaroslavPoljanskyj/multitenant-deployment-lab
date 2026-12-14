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
                var items = await db.Products.ToListAsync();
                return Results.Ok(items);

            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();

            app.MapGet("/products/{id}", async (CatalogDbContext db, Guid id) =>
            {
                var product = await db.Products.FindAsync(id);
                if (product == null)
                {
                    return Results.NotFound();
                }

                if (IsAffectedByS2Bug(product.Id))
                {
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
                }

                return Results.Ok(product);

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
                return Results.Created($"/products/{product.Id}", product);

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

                return Results.Ok(new { product.Id, product.Price });

            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();
        }

        private static bool IsAffectedByS2Bug(Guid productId) =>
            productId.ToByteArray()[15] % 5 == 0;
    }

    public record UpdateProductPriceRequest(decimal Price);
}
