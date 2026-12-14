using Orders.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Orders.Api.Endpoints;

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
