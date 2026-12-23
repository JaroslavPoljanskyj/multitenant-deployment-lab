
using Catalog.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Catalog.Api.Endpoints;
using Prometheus;

namespace Catalog.Api
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
            builder.Services.AddOpenApi();
            builder.Services.AddDbContext<CatalogDbContext>(options =>
                options.UseNpgsql(builder.Configuration.GetConnectionString("CatalogDb")));

            builder.Services.AddHealthChecks();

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
            app.MapProductEndpoints();

            // Configure the HTTP request pipeline.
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
