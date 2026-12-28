using Orders.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Orders.Api.Endpoints;
using Prometheus;

namespace Orders.Api
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            builder.Services.AddOpenApi();
            builder.Services.AddDbContext<OrdersDbContext>(options =>
                options.UseNpgsql(builder.Configuration.GetConnectionString("OrdersDb")));

            builder.Services.AddHealthChecks();

            builder.Services.AddHttpClient<CatalogApiClient>(client =>
            {
                client.BaseAddress = new Uri(builder.Configuration["CatalogApi:BaseUrl"]
                    ?? throw new InvalidOperationException("CatalogApi:BaseUrl is not configured."));
                // Bez tohohle je vychozi timeout HttpClientu 100 s - Orders by pak mohlo cekat na
                // katalog dlouho po tom, co uz zatez (k6, timeout 2 s) vyhodnotila pozadavek jako
                // neuspesny, a dopsat objednavku az poté (stejna trida zavodu jako u CancellationToken
                // v Catalog.Api). 2 s odpovida k6 timeoutu (viz osnova.md).
                client.Timeout = TimeSpan.FromSeconds(2);
            });

            builder.Services.AddAuthorization();
            builder.Services.AddAuthentication("Bearer").AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
                        System.Text.Encoding.UTF8.GetBytes(builder.Configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("JWT Signing Key is not configured.")))
                };
            });

            var app = builder.Build();

            var appVersion = builder.Configuration["APP_VERSION"] ?? "unknown";
            var requestCounter = Metrics.CreateCounter(
                "http_requests_total",
                "Celkovy pocet HTTP pozadavku podle verze sluzby a vysledku.",
                new CounterConfiguration
                {
                    LabelNames = new[] { "version", "status_code" }
                });

            app.Use(async (context, next) =>
            {
                context.Response.Headers["X-App-Version"] = appVersion;
                await next();
                if (context.Request.Path != "/health" && context.Request.Path != "/metrics")
                    requestCounter.WithLabels(appVersion, context.Response.StatusCode.ToString()).Inc();
            });

            app.MapMetrics();
            app.MapOrderEndpoints();

            if (app.Environment.IsDevelopment())
            {
                app.MapOpenApi();
            }

            app.MapHealthChecks("/health");

            app.UseAuthentication();
            app.UseAuthorization();

            app.Run();
        }
    }
}
