using Catalog.Api.Data;
using Catalog.Api.Contracts;
//using Catalog.Api.Data;
using Microsoft.EntityFrameworkCore;
using Catalog.Api.Endpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Authentication.JwtBearer;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Catalog")
    ?? throw new InvalidOperationException("Missing Catalog connection string.");

builder.Services.AddDbContext<CatalogDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => {
        options.Authority = "http://localhost:8080/realms/ecommerce";
        options.Audience = "catalog-api";
        options.MapInboundClaims = false;
        options.TokenValidationParameters.RoleClaimType = "roles";

        // Allow HTTP metadata only during local development.
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CatalogWrite", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireRole("catalog-admin");
    });
});

var app = builder.Build();

app.UseAuthentication();

app.UseAuthorization();

app.MapGet("/", () => "Hello World!");

app.MapProductEndpoints(); 

app.Run();

