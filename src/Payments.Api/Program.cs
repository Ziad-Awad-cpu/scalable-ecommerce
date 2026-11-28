using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ValueGeneration.Internal;
using Npgsql;
using Payments.Api.Contracts;
using Payments.Api.Data;
using Payments.Api.Providers;
using Payments.Api.Services;
using Payments.Api.Workers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Payments")
    ?? throw new InvalidOperationException("Missing Payments connection string.");

builder.Services.AddDbContext<PaymentsDbContext>(options =>
        options.UseNpgsql(connectionString));

builder.Services.AddScoped<IPaymentProvider, SimulatedPaymentProvider>();

//Connect to Orders service
builder.Services.AddHttpClient("Orders", client => {
    client.BaseAddress = new Uri("http://localhost:5082/");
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
        options.Authority = "http://localhost:8080/realms/ecommerce";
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
        
       try
        {
            db.PaymentAttempts.Add(existingAttempt);
            await db.SaveChangesAsync(cancellationToken);
        }

        catch (DbUpdateException ex) when(ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pgEx &&
        (string.Equals(pgEx.ConstraintName, "PK_PaymentAttempts", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(pgEx.ConstraintName, "IX_PaymentAttempts_OrderId", StringComparison.OrdinalIgnoreCase)))
        {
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

app.Run();
