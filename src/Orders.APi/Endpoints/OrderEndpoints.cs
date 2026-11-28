using Microsoft.EntityFrameworkCore;
using Orders.Api.Contracts;
using Orders.Api.Data;
using Orders.Api.Services;
using System.Security.Claims;
namespace Orders.Api.Endpoints;

public static class OrderEnpoints
{
    public static void MapOrderEndpoints(this WebApplication app)
    {
        app.MapGet("/orders/{orderId:guid}", async (
            Guid orderId,
            OrdersDbContext db,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) => {

                if (!Guid.TryParse(user.FindFirst("sub")?.Value, out var customerId))
                {
                    return Results.Forbid();
                }


                var order = await db.Orders
                    .Where(o => o.Id == orderId && o.CustomerId == customerId)
                    .Select(o => new
                    {
                        o.Id,
                        o.CreatedAtUtc,
                        o.Status,
                        o.PaymentStatus,
                        Lines = o.Lines.Select(l => new
                        {
                            l.ProductName,
                            l.Quantity,
                            l.UnitPrice,
                            l.Currency
                        })
                    })
                    .FirstOrDefaultAsync(cancellationToken);

                if (order is null)
                {
                    return Results.NotFound();
                }

                return Results.Ok(order);

            }).RequireAuthorization();

        app.MapPost("/orders/{orderId:guid}/payments/{attemptId:guid}/verify", async (
            Guid orderId,
            Guid attemptId,
            OrdersDbContext db,
            IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken,
            ServiceTokenProvider serviceTokenProvider) =>
        {
            if (orderId == Guid.Empty || attemptId == Guid.Empty)
            {
                return Results.BadRequest("Order id and attempt id are required");
            }

            
            var order = await db.Orders
                .Include(o => o.Lines)
                .SingleOrDefaultAsync(
                    o => o.Id == orderId,
                    cancellationToken);

            if (order is null)
            {
                return Results.NotFound("This order does not exist");
            }

            if (order.Status != OrderStatus.Confirmed)
            {
                return Results.Conflict("this order is not confirmed");
            }

            PaymentAttemptResponse? paymentAttempt;

            try
            {
                var accessToken = await serviceTokenProvider.GetTokenAsync(cancellationToken);
                var paymentClient = httpClientFactory.CreateClient("Payments");

                using var paymentRquest = new HttpRequestMessage(HttpMethod.Get,
                    $"payments/attempts/{attemptId}");

                paymentRquest.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                using var paymentResponse = await paymentClient.SendAsync(paymentRquest, cancellationToken);

                if (paymentResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return Results.NotFound("Payment attempt was not found.");
                }

                if (!paymentResponse.IsSuccessStatusCode)
                {
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }

                paymentAttempt = await paymentResponse.Content
                    .ReadFromJsonAsync<PaymentAttemptResponse>(cancellationToken);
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

            if (paymentAttempt is null)
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            if (paymentAttempt.AttemptId != attemptId)
            {
                return Results.Json(
                    new { error = "Payments service returned a mismatched attempt ID." },
                    statusCode: StatusCodes.Status502BadGateway);
            }

            if (paymentAttempt.OrderId != order.Id)
            {
                return Results.Conflict("order Id does not match.");
            }

            const int succeededPaymentStatus = 1;

            if (paymentAttempt.Status != succeededPaymentStatus)
            {
                return Results.Conflict("Payment attempt has not succeeded.");
            }

            if (order.Lines is null || order.Lines.Count == 0 ||
                order.Lines.Any(line =>
                    line is null || line.Quantity <= 0 || line.UnitPrice <= 0))
            {
                return Results.Conflict("Order has no valid payable lines.");
            }

            var expectedTotal = order.Lines.Sum(line => line.Quantity * line.UnitPrice);

            if (paymentAttempt.Amount != expectedTotal)
            {
                return Results.Conflict("Payment attempt amount does not match the order total.");
            }

            if (string.IsNullOrWhiteSpace(paymentAttempt.Currency))
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            if (order.Lines.Any(line =>
                line is null || !string.Equals(
                    line.Currency?.Trim(),
                    paymentAttempt.Currency?.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
            {
                return Results.Conflict("Payment attempt currency does not match order line currency.");
            }

            var updatedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Orders"
                SET "PaymentStatus" = {(int)OrderPaymentStatus.Paid}
                WHERE "Id" = {orderId}
                AND "Status" = {(int)OrderStatus.Confirmed}
                AND "PaymentStatus" = {(int)OrderPaymentStatus.Unpaid}
                """, cancellationToken);

            await db.Entry(order).ReloadAsync(cancellationToken);

            // Return success for a newly paid order or repeated verification.
            if (order.PaymentStatus == OrderPaymentStatus.Paid)
            {
                return Results.Ok(new
                {
                    orderId = order.Id,
                    paymentStatus = order.PaymentStatus
                });
            }

            return Results.Conflict("Order no longer satisfies the conditions required to mark payment as paid.");
        }).RequireAuthorization("PaymentsOrderVerify");

        app.MapGet("/internal/orders/{orderId:guid}/payment-details", async (Guid orderId,
            OrdersDbContext db,
            CancellationToken cancellationToken) =>
        {
            var order = await db.Orders
                .AsNoTracking()
                .Where(o => o.Id == orderId)
                .Select(o => new
                {
                    o.Id,
                    o.Status,
                    o.CustomerId,
                    Lines = o.Lines.Select(line => new
                    {
                        line.Quantity,
                        line.UnitPrice,
                        line.Currency
                    })
                })
                .SingleOrDefaultAsync(cancellationToken);

            if(order is null)
            {
                return Results.NotFound();
            }
            return Results.Ok(order);
        }).RequireAuthorization("PaymentsOrderRead");
    } 
}