using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ValueGeneration.Internal;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Payments.Api.Contracts;
using Payments.Api.Data;
using Payments.Api.Providers;
using Payments.Api.Services;
using Payments.Api.Workers;
using System.Runtime.Intrinsics.Arm;
using System.Security.Claims;
using static System.Runtime.InteropServices.JavaScript.JSType;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Payments")
    ?? throw new InvalidOperationException("Missing Payments connection string.");

builder.Services.AddDbContext<PaymentsDbContext>(options =>
        options.UseNpgsql(connectionString));

builder.Services.AddScoped<IPaymentProvider, SimulatedPaymentProvider>();

//Connect to Orders service
builder.Services.AddHttpClient("Orders", client => {
    client.BaseAddress = new Uri(
        builder.Configuration["Orders:BaseUrl"] ?? "http://localhost:5082/");
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddScoped<PaymentProcessingService>();

builder.Services.AddHostedService<PendingPaymentWorker>();

builder.Services.AddScoped<OrderPaymentNotificationService>();

builder.Services.AddHostedService<OrderPaymentNotificationWorker>();

builder.Services.AddHttpClient("Keycloak", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddSingleton<ServiceTokenProvider>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => {
        options.Authority = builder.Configuration["Keycloak:Authority"]
                 ?? "http://localhost:8080/realms/ecommerce";
        options.MetadataAddress = builder.Configuration["Keycloak:MetadataAddress"];
        options.Audience = "payments-api";
        options.MapInboundClaims = false;

        // Allow HTTP metadata only during local development.
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    });

builder.Services.AddAuthorization(options => {
    options.AddPolicy("OrdersPaymentAttemptRead", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("azp", "orders-service");
        policy.RequireClaim("permission", "payments.attempt-read");
    });
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("OrdersPaymentGateClose", policy => {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("azp", "orders-service");
        policy.RequireClaim("payment_gate_permission", "payments.close-gate");
    });    
});

// Connect to OpenTelemetry
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource =>
            resource.AddService("payments-api"))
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

app.MapGet("/", () => "Hello World!");

app.MapPost("/payments/attempts", async (
    CreatePaymentAttemptRequest request,
    PaymentsDbContext db,
    IHttpClientFactory httpClientFactory,
    ServiceTokenProvider serviceTokenProvider,
    PaymentProcessingService paymentProcessingService,
    ClaimsPrincipal user,
    CancellationToken cancellationToken) =>
{
    if(request.AttemptId == Guid.Empty || request.OrderId == Guid.Empty)
    {
        return Results.BadRequest("Attempt id or Order id cannot be empty");
    }

    if(!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
    {
        return Results.Forbid();
    }

    OrderResponse? order;

    try
    {
        var accessToken = await serviceTokenProvider
            .GetTokenAsync(cancellationToken);

        var orderClient = httpClientFactory.CreateClient("Orders");

        using var orderRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"internal/orders/{request.OrderId}/payment-details");

        orderRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", accessToken);

        using var orderResponse = await orderClient.SendAsync(
            orderRequest, cancellationToken);

        if (orderResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return Results.NotFound("Order was not found.");
        }

        if (!orderResponse.IsSuccessStatusCode)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }

        order = await orderResponse.Content.ReadFromJsonAsync<OrderResponse>(
            cancellationToken: cancellationToken);
    }
    catch (HttpRequestException)
    {
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
    catch (OperationCanceledException)
        when (!cancellationToken.IsCancellationRequested)
    {
        return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
    }
    catch (System.Text.Json.JsonException)
    {
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }

    if (order is null)
    {
        return Results.Json(
        new { error = "Invalid or empty order response from Orders service." },
        statusCode: StatusCodes.Status502BadGateway);
    }

    if(order.Id != request.OrderId)
    {
        return Results.Json(new {error = "Orders service returned a mismatched order ID." },
            statusCode: StatusCodes.Status502BadGateway);
    }

    // return 404 rather than 403 so another customer's order existence is not disclosed.
    if (order.CustomerId != customerId)
    {
       return Results.NotFound("Order was not found.");
    }

    //Identify repeated attempt
    var existingAttempt = await db.PaymentAttempts
    .SingleOrDefaultAsync(attempt => attempt.Id == request.AttemptId, cancellationToken);

    if(existingAttempt is not null && existingAttempt.OrderId != request.OrderId)
    {
        return Results.Conflict("Attempt ID is already associated with a different order.");
    }

    if(existingAttempt is { Status: PaymentAttemptStatus.Succeeded })
    {
        return Results.Ok(new {
            attemptId = existingAttempt.Id,
            orderId = existingAttempt.OrderId,
            status = existingAttempt.Status
        });
    }
    if(existingAttempt is { Status: PaymentAttemptStatus.Declined })
    {
        return Results.Json(
        new
        {
            attemptId = existingAttempt.Id,
            orderId = existingAttempt.OrderId,
            status = existingAttempt.Status
        },
        statusCode: StatusCodes.Status409Conflict);
    }
    // New Attempt
    if (existingAttempt is null)
    { 
        if (order.Status != 1)
        {
            return Results.Conflict("Only confirmed orders can be paid.");
        }
        if (order.Lines is null || order.Lines.Count == 0 ||
        order.Lines.Any(line => line is null || line.Quantity <= 0 || line.UnitPrice <= 0))
        {
            return Results.Json(
            new { error = "Order contains no valid line items for payment." },
            statusCode: StatusCodes.Status502BadGateway);
        }

        var firstCurrency = order.Lines[0].Currency?.Trim();

        if (string.IsNullOrWhiteSpace(firstCurrency) || firstCurrency.Length != 3
                || !firstCurrency.All(char.IsAsciiLetter))
        {
            return Results.Json(
            new { error = "Order contains an invalid currency code." },
            statusCode: StatusCodes.Status502BadGateway);
        }

        var hasInvalidOrMixedCurrency = order.Lines.Skip(1).Any(line =>
        {
            var currency = line.Currency?.Trim();
            return string.IsNullOrWhiteSpace(currency) ||
               currency.Length != 3 ||
               !currency.All(char.IsAsciiLetter) ||
               !string.Equals(currency, firstCurrency, StringComparison.OrdinalIgnoreCase);
        });
        if (hasInvalidOrMixedCurrency)
        {
            return Results.Json(
            new { error = "Order contains invalid or mixed currencies across line items." },
            statusCode: StatusCodes.Status502BadGateway);
        }
        var currencyCode = firstCurrency.ToUpperInvariant();

        //Calculate the total amount for the order
        var totalAmount = order.Lines.Sum(line => line.Quantity * line.UnitPrice);

        existingAttempt = new PaymentAttempt {
            Id = request.AttemptId,
            OrderId = request.OrderId,
            Amount = totalAmount,
            Currency = currencyCode,
            Status = PaymentAttemptStatus.Pending,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Create an open gate if this order doesn't have one.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "OrderPaymentGates" ("OrderId", "IsClosed")
                    VALUES ({request.OrderId}, FALSE)
                    ON CONFLICT ("OrderId") DO NOTHING
                    """, cancellationToken);

            // Lock the gate until this transaction commits or rolls back.
            var gate = await db.OrderPaymentGates
                .FromSqlInterpolated($"""
                SELECT *
                FROM "OrderPaymentGates"
                WHERE "OrderId" = {request.OrderId}
                FOR UPDATE
                """)
                .AsNoTracking()
                .SingleAsync(cancellationToken);

            if (gate.IsClosed)
            {
                await transaction.RollbackAsync(cancellationToken);

                return Results.Conflict(
                    "Payments are closed for this order.");
            }

            db.PaymentAttempts.Add(existingAttempt);
            await db.SaveChangesAsync(cancellationToken);

            // Commit immediately so the Pending attempt is saved and the FOR UPDATE lock is released
            await transaction.CommitAsync(cancellationToken);
        }

        catch (DbUpdateException ex) when(ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pgEx &&
        (string.Equals(pgEx.ConstraintName, "PK_PaymentAttempts", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(pgEx.ConstraintName, "IX_PaymentAttempts_OrderId", StringComparison.OrdinalIgnoreCase)))
        {
            // Roll back the aborted Postgres transaction before running any recovery queries
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();

            existingAttempt = await db.PaymentAttempts
            .SingleOrDefaultAsync(attempt => attempt.Id == request.AttemptId, cancellationToken);

            if (existingAttempt is null)
            {
                return Results.Conflict("Another pending or successful payment attempt already exists for this order.");
            }

            if (existingAttempt is not null && existingAttempt.OrderId != request.OrderId)
            {
                return Results.Conflict("Attempt ID is already associated with a different order.");
            }
            if (existingAttempt is { Status: PaymentAttemptStatus.Succeeded })
            {
                return Results.Ok(new
                {
                    attemptId = existingAttempt.Id,
                    orderId = existingAttempt.OrderId,
                    status = existingAttempt.Status
                });
            }
            if (existingAttempt is { Status: PaymentAttemptStatus.Declined })
            {
                return Results.Json(
                new
                {
                    attemptId = existingAttempt.Id,
                    orderId = existingAttempt.OrderId,
                    status = existingAttempt.Status
                },
                statusCode: StatusCodes.Status409Conflict);
            }
        }
    }
    if (existingAttempt is null)
    {
        throw new InvalidOperationException(
            "A payment attempt must exist before contacting the provider.");
    }

    return await paymentProcessingService.ProcessAsync(
     existingAttempt, cancellationToken);

}).RequireAuthorization();

app.MapGet("/payments/attempts/{attemptId:guid}", async (Guid attemptId, PaymentsDbContext db, CancellationToken cancellationToken) =>
{
    if(attemptId == Guid.Empty)
    {
        return Results.BadRequest("Attempt id is required.");
    }

    var attempt = await db.PaymentAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == attemptId, cancellationToken);

    if(attempt is null)
    {
        return Results.NotFound("This attempt does not exist.");
    }
    return Results.Ok(new
    {
        attemptId = attempt.Id,
        orderId = attempt.OrderId,
        amount = attempt.Amount,
        currency = attempt.Currency,
        status = attempt.Status
    });
}).RequireAuthorization("OrdersPaymentAttemptRead");

app.MapPost("/internal/orders/{orderId:guid}/payment-gate/close", async (Guid orderId, PaymentsDbContext db,
    CancellationToken cancellationToken) =>
{
    if(orderId == Guid.Empty)
    {
        return Results.BadRequest("Order id cannot be empty");
    }

    await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

    // Create an open gate if this order doesn't have one.
    await db.Database.ExecuteSqlInterpolatedAsync($""" 
        INSERT INTO "OrderPaymentGates" ("OrderId", "IsClosed")
        VALUES ({orderId}, FALSE)
        ON CONFLICT ("OrderId") 
        DO NOTHING
        """, cancellationToken);

    // Lock the gate until this transaction commits or rolls back.
    var gate = await db.OrderPaymentGates
        .FromSqlInterpolated($"""
                SELECT *
                FROM "OrderPaymentGates"
                WHERE "OrderId" = {orderId}
                FOR UPDATE
                """)
        .AsNoTracking()
        .SingleAsync(cancellationToken);

    if (gate.IsClosed)
    {
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { orderId, isClosed = true });

    }

    // Check for any Pending or Succeeded payment attempt for this order
    var blockingStatus = await db.PaymentAttempts
       .Where(a => a.OrderId == orderId &&
           (a.Status == PaymentAttemptStatus.Pending ||
            a.Status == PaymentAttemptStatus.Succeeded))
       .Select(a => (PaymentAttemptStatus?)a.Status)
       .SingleOrDefaultAsync(cancellationToken);

    if(blockingStatus is not null)
    {
        var reason = blockingStatus.Value switch {
            PaymentAttemptStatus.Pending => "PaymentPending",
            PaymentAttemptStatus.Succeeded => "PaymentSucceeded",
            _ => throw new InvalidOperationException($"Unexpected blocking status: {blockingStatus.Value}")
        };
        await transaction.RollbackAsync(cancellationToken);
        return Results.Conflict(new {
            orderId,
            reason
        });

    }
    // Otherwise->mark closed, save, commit, and return 200
    await db.Database.ExecuteSqlInterpolatedAsync($"""
    UPDATE "OrderPaymentGates"
    SET "IsClosed" = TRUE
    WHERE "OrderId" = {orderId}
    """, cancellationToken);

    await transaction.CommitAsync(cancellationToken);

    return Results.Ok(new { orderId, isClosed = true });

}).RequireAuthorization("OrdersPaymentGateClose");

app.Run();
public partial class Program { }
