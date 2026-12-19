using Cart.Api.Contracts;
using Cart.Api.Data;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using Npgsql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Security.Claims;
var builder = WebApplication.CreateBuilder(args);

var connectionString  = builder.Configuration.GetConnectionString("Cart")
    ?? throw new InvalidOperationException("Missing Cart connection string.");

builder.Services.AddDbContext<CartDbContext>(options =>
    options.UseNpgsql(connectionString));

// Connect to Catalog API
builder.Services.AddHttpClient("Catalog", client =>
{
    client.BaseAddress = new Uri(
    builder.Configuration["Catalog:BaseUrl"] ?? "http://localhost:5080/");
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Keycloak:Authority"]
            ?? "http://localhost:8080/realms/ecommerce";

        options.MetadataAddress = builder.Configuration["Keycloak:MetadataAddress"];
        options.Audience = "cart-api";
        options.MapInboundClaims = false;

        // Allow HTTP metadata only during local development.
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    });

builder.Services.AddAuthorization();

var app = builder.Build();

app.UseAuthentication();

app.UseAuthorization();

app.MapGet("/", () => "Hello World!");

//var testCartId = Guid.Parse("11111111-1111-1111-1111-111111111111");

app.MapPost("/cart/items", async (AddCartItemRequest request,
    IHttpClientFactory httpClientFactory,
    CartDbContext db, ClaimsPrincipal user) =>
{
    if (!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
    {
        return Results.Forbid();
    }

    if (request.ProductId <= 0 || request.Quantity <= 0)
    {
        return Results.BadRequest("Product ID and quantity must be greater than zero.");
    }

    CatalogProductResponse? product;
    try
    {
        var catalogClient = httpClientFactory.CreateClient("Catalog");
        using var catalogResponse = await catalogClient.GetAsync($"products/{request.ProductId}");

        if (catalogResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return Results.NotFound("Product was not found in the catalog");
        }

        if (!catalogResponse.IsSuccessStatusCode)
        {
            return Results.StatusCode(502); // Bad Gateway — could not communicate with the catalog service
        }

        product = await catalogResponse.Content.ReadFromJsonAsync<CatalogProductResponse>();

        if (product is null)
        {
            return Results.StatusCode(502); // Bad Gateway — could not communicate with the catalog service 
        }
    }
    catch (HttpRequestException)
    {
        return Results.StatusCode(502); // Bad Gateway — could not communicate with the catalog service
    }
    
    var upsertSql = """
        INSERT INTO "CartItems" ("CartId", "ProductId", "Quantity", "ProductNameAtAdd", "UnitPriceAtAdd", "CurrencyAtAdd")
        VALUES (@cartId, @productId, @quantity, @productNameAtAdd, @unitPriceAtAdd, @currencyAtAdd)
        ON CONFLICT ("CartId", "ProductId")
        DO UPDATE SET "Quantity" = "CartItems"."Quantity" + EXCLUDED."Quantity"
        RETURNING "Quantity";
        """;

    await db.Database.OpenConnectionAsync();

    try
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var command = new NpgsqlCommand(upsertSql, connection);

        command.Parameters.AddWithValue("cartId", customerId);
        command.Parameters.AddWithValue("productId", product.Id);
        command.Parameters.AddWithValue("quantity", request.Quantity);
        command.Parameters.AddWithValue("productNameAtAdd", product.Name);
        command.Parameters.AddWithValue("unitPriceAtAdd", product.Price);
        command.Parameters.AddWithValue("currencyAtAdd", product.Currency);

        var savedQuantity = (int)(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("The upsert returned no quantity."));

        return Results.Ok(new { quantity = savedQuantity });
    }
    finally
    {
        await db.Database.CloseConnectionAsync(); // Ensure the connection is closed even if an exception occurs
    }
}).RequireAuthorization();

app.MapGet("/cart/items", async(CartDbContext db, ClaimsPrincipal user) =>
{
    if (!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
    {
        return Results.Forbid();
    }

    var items = await db.CartItems
    .Where(ci => ci.CartId == customerId)
    .OrderBy(ci => ci.ProductId)
    .Select(ci => new
    {
        ci.ProductId,
        ci.Quantity,
        ci.ProductNameAtAdd,
        ci.UnitPriceAtAdd,
        ci.CurrencyAtAdd
    })
    .ToListAsync();

    return Results.Ok(items);
}).RequireAuthorization();

app.MapDelete("/cart/items/{productId:int}", async(int productId, CartDbContext db, ClaimsPrincipal user) => {

    if (!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
    {
        return Results.Forbid();
    }

    var deletedRowCount = await db.CartItems
    .Where(ci => ci.CartId == customerId && ci.ProductId == productId)
    .ExecuteDeleteAsync();

    if (deletedRowCount > 0)
    {
        return Results.NoContent(); // return 204 No Content if an item was deleted
    }

    return Results.NotFound(); // return 404 Not Found if no item was deleted
}).RequireAuthorization();

app.Run();

public partial class Program { }