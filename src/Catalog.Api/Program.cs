
using Catalog.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Catalog.Api.Endpoints;

namespace Catalog.Api
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Add services to the container.
            builder.Services.AddAuthorization();

            // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
            builder.Services.AddOpenApi();
            builder.Services.AddDbContext<CatalogDbContext>(options =>
                options.UseNpgsql(builder.Configuration.GetConnectionString("CatalogDb")));

            builder.Services.AddHealthChecks();

            var app = builder.Build();

            app.MapProductEndpoints();
            // Configure the HTTP request pipeline.
            if (app.Environment.IsDevelopment())
            {
                app.MapOpenApi();
            }

            app.MapHealthChecks("/health");
            app.UseAuthorization();

            app.Run();
        }
    }
}
