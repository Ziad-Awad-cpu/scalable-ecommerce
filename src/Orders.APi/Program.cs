using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orders.Api.Contracts;
using Orders.Api.Data;
using Orders.Api.Endpoints;
using Orders.Api.Services;
using System.Net.Http.Json;
using Orders.Api.Workers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Missing Orders connection string.");

builder.Services.AddDbContext<OrdersDbContext>(options =>
    options.UseNpgsql(connectionString));


// Connect to Cart Service
builder.Services.AddHttpClient("Cart", client => {

    client.BaseAddress = new Uri(
    builder.Configuration["Cart:BaseUrl"] ?? "http://localhost:5081/");
});

// Connect to Catalog Service
builder.Services.AddHttpClient("Catalog", client =>
{
    client.BaseAddress = new Uri(
    builder.Configuration["Catalog:BaseUrl"] ?? "http://localhost:5080/");
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Connect to Inventory Service
builder.Services.AddHttpClient("Inventory", client => {
    client.BaseAddress = new Uri(
    builder.Configuration["Inventory:BaseUrl"] ?? "http://localhost:5083/");
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Connect to Payments Service
builder.Services.AddHttpClient("Payments", client => {
    client.BaseAddress = new Uri(
    builder.Configuration["Payments:BaseUrl"] ?? "http://localhost:5084/");
    client.Timeout = TimeSpan.FromSeconds(5);
});

// Connect to Keycloak token endpoint
builder.Services.AddHttpClient("Keycloak", client => {
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddSingleton<ServiceTokenProvider>();

builder.Services.AddScoped<OrderStockService>();

builder.Services.AddHostedService<PendingStockWorker>();

builder.Services.AddScoped<OrderCancellationService>();

builder.Services.AddHostedService<PendingCancellationWorker>();

builder.Services.AddSingleton<IOrderEventPublisher, RabbitMqOrderEventPublisher>();

builder.Services.AddHostedService<OutboxPublisherWorker>();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Keycloak:Authority"]
                ?? "http://localhost:8080/realms/ecommerce";
        options.MetadataAddress = builder.Configuration["Keycloak:MetadataAddress"];
        options.Audience = "orders-api";
        options.MapInboundClaims = false;

        // Allow HTTP metadata only during local development.
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("PaymentsOrderRead", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("azp", "payments-service");
        policy.RequireClaim("permission", "orders.payment-read");
    });
});

builder.Services.AddAuthorization(options => {
    options.AddPolicy("PaymentsOrderVerify", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("azp", "payments-service");
        policy.RequireClaim("payment_verification_permission", "orders.payment-verify");
    });
});

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource =>
            resource.AddService("orders-api"))
        .WithTracing(tracing => tracing
            .AddSource(OutboxPublisherWorker.ActivitySourceName)
            .AddAspNetCoreInstrumentation() // captures requests entering Orders from Postman
            .AddHttpClientInstrumentation() // captures calls leaving Orders for other services
            .AddOtlpExporter(options =>
            {
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Endpoint =
                    new Uri("http://localhost:4318/v1/traces");
            }));
}

var app = builder.Build();

app.UseAuthentication();

app.UseAuthorization();

app.MapGet("/", () => "Hello World!");


app.MapCheckoutEndpoints();
app.MapOrderEndpoints();
app.Run();
public partial class Program { }