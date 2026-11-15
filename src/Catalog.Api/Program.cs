using Catalog.Api.Data;
using Catalog.Api.Contracts;
//using Catalog.Api.Data;
using Microsoft.EntityFrameworkCore;
using Catalog.Api.Endpoints;
using Microsoft.Extensions.Logging.Abstractions;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Catalog")
    ?? throw new InvalidOperationException("Missing Catalog connection string.");

builder.Services.AddDbContext<CatalogDbContext>(options =>
    options.UseNpgsql(connectionString));

var app = builder.Build();

app.MapGet("/", () => "Hello World!");

app.MapProductEndpoints(); 

app.Run();

