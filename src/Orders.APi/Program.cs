using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orders.Api.Contracts;
using Orders.Api.Data;
using Orders.Api.Endpoints;
using Orders.Api.Services;
using System.Net.Http.Json;
using Orders.Api.Workers;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Missing Orders connection string.");

builder.Services.AddDbContext<OrdersDbContext>(options =>
    options.UseNpgsql(connectionString));


// Connect to Cart Service
builder.Services.AddHttpClient("Cart", client => { 

    client.BaseAddress = new Uri("http://localhost:5081/");
});

// Connect to Catalog Service
builder.Services.AddHttpClient("Catalog", client =>
{
    client.BaseAddress = new Uri("http://localhost:5080");
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Connect to Inventory Service
builder.Services.AddHttpClient("Inventory", client => {
    client.BaseAddress = new Uri("http://localhost:5083/");
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Connect to Payments Service
builder.Services.AddHttpClient("Payments", client => {
    client.BaseAddress = new Uri("http://localhost:5084/");
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddScoped<OrderStockService>();

builder.Services.AddHostedService<PendingStockWorker>();
var app = builder.Build();

app.MapGet("/", () => "Hello World!");


app.MapCheckoutEndpoints();
app.MapOrderEndpoints();
app.Run();
