using Inventory.Api.Contracts;
using Inventory.Api.Data;
using Inventory.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.Security.Claims;
using OpenTelemetry.Exporter;


var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Inventory")
    ?? throw new InvalidOperationException("Missing Inventory connection string.");

builder.Services.AddDbContext<InventoryDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => {
        options.Authority = builder.Configuration["Keycloak:Authority"]
            ?? "http://localhost:8080/realms/ecommerce";
        options.MetadataAddress = builder.Configuration["Keycloak:MetadataAddress"];
        options.Audience = "inventory-api";
        options.MapInboundClaims = false;

        // Allow HTTP metadata only during local development.
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    });

builder.Services.AddAuthorization(options => {
    options.AddPolicy("OrdersInventoryReserve", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("azp", "orders-service");
        policy.RequireClaim("inventory_reservation_permission", "inventory.reserve");
    });
});

builder.Services.AddAuthorization(options => {
    options.AddPolicy("OrdersInventoryRelease", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("azp", "orders-service");
        policy.RequireClaim("inventory_release_permission", "inventory.release");
    });
});

builder.Services.AddScoped<ReservationReleaseService>();

// Connect to OpenTelemetry
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource =>
            resource.AddService("inventory-api"))
        .WithTracing(tracing => tracing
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

app.MapGet("/", () => "Inventory API");

app.MapGet("/stock/{productId:int}", async (int productId, InventoryDbContext db) =>
{
    var stock = await db.StockItems
    .Where(item => item.ProductId == productId)
    .Select(item => new
    {
        item.ProductId,
        item.OnHandQuantity,
        item.ReservedQuantity,
        AvailableQuantity = item.OnHandQuantity - item.ReservedQuantity

    })
    .FirstOrDefaultAsync();

    if(stock is null)
    {
        return Results.NotFound();
    }

    return Results.Ok(stock);
});

app.MapPost("/stock/reservations", async (CreateStockReservationRequest request, InventoryDbContext db) =>
{
    if(request.OrderId == Guid.Empty)
    {
        return Results.BadRequest("Order Id is required.");
    }

    if(request.Lines is null || request.Lines.Count == 0)
    {
        return Results.BadRequest("At least one reservation line is required.");
    }

    if(request.Lines.Any(line => line is null || line.ProductId <= 0 || line.Quantity <= 0))
    {
        return Results.BadRequest("Each line must have a positive product ID and quantity.");
    }

    if(request.Lines.Select(line => line.ProductId).Distinct().Count() != request.Lines.Count)
    {
        return Results.BadRequest("Duplicate product IDs are not allowed.");
    }

    var existingReservation = await db.StockReservations
    .AsNoTracking()
    .Include(reservation => reservation.Lines)
    .SingleOrDefaultAsync(reservation => reservation.OrderId == request.OrderId);

    if(existingReservation is not null)
    {
        var sameLines = existingReservation.Lines.Count == request.Lines.Count
        && existingReservation.Lines.All(saved =>
        request.Lines.Any(line => line.ProductId == saved.ProductId && line.Quantity == saved.Quantity));

        if (!sameLines)
        {
            return Results.Conflict("This order already has a reservation with different items or quantities.");
        }

        if(existingReservation.Status == ReservationStatus.Released)
        {
            return Results.Conflict("This order's reservation was already released.");
        }

        return Results.Ok(new
        {
            reservationId = existingReservation.Id
        });
    }
    await using var transaction = await db.Database.BeginTransactionAsync();

    var reservation = new StockReservation {
        Id = Guid.NewGuid(),
        OrderId = request.OrderId,
        CreatedAtUtc = DateTimeOffset.UtcNow
    };

    db.StockReservations.Add(reservation);

    try
    {
        // Claim this order ID before changing stock.
        await db.SaveChangesAsync();
    }
    catch (DbUpdateException exception) when (
    exception.InnerException is PostgresException
    {
        SqlState: PostgresErrorCodes.UniqueViolation,
        ConstraintName: "IX_StockReservations_OrderId"
    })
    {
        await transaction.RollbackAsync();
        db.ChangeTracker.Clear();

         var savedReservation = await db.StockReservations
        .AsNoTracking()
        .Include(saved => saved.Lines)
        .SingleAsync(saved => saved.OrderId == request.OrderId);

        var sameLines = savedReservation.Lines.Count == request.Lines.Count
        && savedReservation.Lines.All(saved =>
        request.Lines.Any(line =>
            line.ProductId == saved.ProductId
            && line.Quantity == saved.Quantity));

        if (!sameLines)
        {
            return Results.Conflict("This order already has a reservation with different items or quantities.");
        }

        if (savedReservation.Status == ReservationStatus.Released)
        {
            return Results.Conflict("This order's reservation was already released.");
        }

        return Results.Ok(new { reservationId = savedReservation.Id });
    }

    foreach(var line in request.Lines.OrderBy(line => line.ProductId))
    {
        var updatedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "StockItems"
            SET "ReservedQuantity" = "ReservedQuantity" + {line.Quantity}
            WHERE "ProductId" = {line.ProductId}
              AND "OnHandQuantity" - "ReservedQuantity" >= {line.Quantity};
            """);

        if (updatedRows == 0)
        {
            await transaction.RollbackAsync();

            return Results.Conflict($"Insufficient stock or unknown product: {line.ProductId}.");
        }
        reservation.Lines.Add(new StockReservationLine
        {
            ReservationId = reservation.Id,
            ProductId = line.ProductId,
            Quantity = line.Quantity
        });
    }

    await db.SaveChangesAsync();
    await transaction.CommitAsync();

    return Results.Ok(new { reservationId = reservation.Id });

}).RequireAuthorization("OrdersInventoryReserve");


app.MapPost("/stock/reservations/{reservationId:guid}/release", async (Guid reservationId,
    ReservationReleaseService releaseService,
    CancellationToken cancellationToken) =>{

        return await releaseService.ReleaseAsync(reservationId, cancellationToken);
}).RequireAuthorization("OrdersInventoryRelease");


app.MapPost("/stock/reservations/by-order/{orderId:guid}/release", async (Guid orderId,
    ReservationReleaseService releaseService,
    CancellationToken cancellationToken, InventoryDbContext db) =>
{
    // Reject an empty orderId with 400
    if (orderId == Guid.Empty) 
    {
        return Results.BadRequest();
    }

    // Find the reservation ID using its unique OrderId (projected to Guid?).
    var reservationId = await db.StockReservations
    .AsNoTracking()
    .Where(r => r.OrderId == orderId)
    .Select(r => (Guid?)r.Id)
    .SingleOrDefaultAsync(cancellationToken);

    // Return 404 if no reservation exists
    if(reservationId is null)
    {
        return Results.NotFound();
    }

    return await releaseService.ReleaseAsync(reservationId.Value, cancellationToken);

}).RequireAuthorization("OrdersInventoryRelease");
app.Run();
