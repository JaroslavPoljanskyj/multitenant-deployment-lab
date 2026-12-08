using Microsoft.EntityFrameworkCore;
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

            app.MapPost("/orders", async (OrdersDbContext db, Order order, HttpContext httpContext) =>
            {
                var tenantId = httpContext.User.FindFirst("tenant_id")?.Value;
                if (tenantId == null)
                {
                    return Results.Unauthorized();
                }
                order.TenantId = Guid.Parse(tenantId);

                db.Orders.Add(order);
                await db.SaveChangesAsync();
                return Results.Created($"/orders/{order.Id}", order);
            }).RequireAuthorization().AddEndpointFilter<TenantContextFilter>();
        }
    }
}
