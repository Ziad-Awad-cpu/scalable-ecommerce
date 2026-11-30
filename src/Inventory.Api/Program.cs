using Inventory.Api.Data;
using Inventory.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Inventory")
    ?? throw new InvalidOperationException("Missing Inventory connection string.");

builder.Services.AddDbContext<InventoryDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => {
        options.Authority = "http://localhost:8080/realms/ecommerce";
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

app.MapPost("/stock/reservations/{reservationId:guid}/release", async (Guid reservationId, InventoryDbContext db) =>
{
    var reservation = await db.StockReservations
    .AsNoTracking()
    .Include(r => r.Lines)
    .SingleOrDefaultAsync(r => r.Id == reservationId);

    if(reservation is null)
    {
        return Results.NotFound();
    }

    if(reservation.Status == ReservationStatus.Released)
    {
        return Results.Ok(new
        {
            reservationId = reservation.Id,
            status = "Released"
        });
    }
    await using var transaction = await db.Database.BeginTransactionAsync();

    var claimedRows = await db.Database.ExecuteSqlInterpolatedAsync($""" 
        UPDATE "StockReservations"
        SET "Status" = {(int)ReservationStatus.Released}
        WHERE "Id" = {reservationId}
        AND "Status" = {(int)ReservationStatus.Active}
        """);

    if (claimedRows == 0)
    {
        await transaction.RollbackAsync();

        return Results.Ok(new
        {
            reservationId,
            status = "Released"
        });
    }

    foreach(var line in reservation.Lines.OrderBy(line => line.ProductId))
    {
        var updatedRows = await db.Database.ExecuteSqlInterpolatedAsync($""" 
            UPDATE "StockItems" 
            SET "ReservedQuantity" = "ReservedQuantity" - {line.Quantity}
            WHERE "ProductId" = {line.ProductId}
            AND "ReservedQuantity" >= {line.Quantity};
            """);

        if(updatedRows != 1)
        {
            await transaction.RollbackAsync();

            return Results.Conflict(
                "Stock quantities are inconsistent. Reservation was not released.");
        }
    }
    await transaction.CommitAsync();
    return Results.Ok(new
    {
        reservationId,
        status = "Released"
    });

}).RequireAuthorization("OrdersInventoryRelease");
app.Run();
