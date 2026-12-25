using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orders.Api;
using Orders.Api.Domain;
using Orders.Api.Infrastructure;

namespace Orders.Api.Endpoints
{
    public static class OrderEndpoints
    {
        public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapGet("/orders", async (OrdersDbContext db) =>
            {
                var items = await db.Orders.ToListAsync();
                return Results.Ok(items);
            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();

            app.MapGet("/orders/{id}", async (OrdersDbContext db, Guid id) =>
            {
                var order = await db.Orders.FindAsync(id);
                if (order == null)
                {
                    return Results.NotFound();
                }
                return Results.Ok(order);
            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();

            app.MapPost("/orders", async (OrdersDbContext db, CatalogApiClient catalogApiClient, CreateOrderRequest request, HttpContext httpContext, ILogger<Program> logger) =>
            {
                var tenantId = httpContext.User.FindFirst("tenant_id")?.Value;
                if (tenantId == null)
                {
                    return Results.Unauthorized();
                }

                var authorizationHeader = httpContext.Request.Headers["Authorization"].ToString();

                ProductDto? product;
                try
                {
                    product = await catalogApiClient.GetProductAsync(request.ProductId, authorizationHeader);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    logger.LogWarning(ex, "Volani katalogu pro produkt {ProductId} selhalo", request.ProductId);
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }

                if (product == null)
                {
                    return Results.NotFound();
                }

                if (product.Price <= 0)
                {
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }

                var order = new Order
                {
                    TenantId = Guid.Parse(tenantId),
                    ProductId = request.ProductId,
                    Price = product.Price
                };

                db.Orders.Add(order);
                await db.SaveChangesAsync();
                return Results.Created($"/orders/{order.Id}", order);
            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();
        }
    }

    public record CreateOrderRequest(Guid ProductId);
}
