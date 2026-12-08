using Microsoft.EntityFrameworkCore;

namespace Catalog.Api.Infrastructure
{
    public class TenantContextFilter : IEndpointFilter
    {
        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var tenantId = context.HttpContext.User.FindFirst("tenant_id")?.Value;
            if (tenantId == null)
            {
                return Results.Unauthorized();
            }
            Guid tenantGuid = Guid.Parse(tenantId);

            var db = context.HttpContext.RequestServices.GetRequiredService<CatalogDbContext>();

            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('app.tenant_id', {tenantGuid.ToString()}, true)");

            var result = await next(context);

            await transaction.CommitAsync();

            return result;
        }
    }
}
