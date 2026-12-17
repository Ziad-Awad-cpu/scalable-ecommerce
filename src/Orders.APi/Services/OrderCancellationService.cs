using Microsoft.EntityFrameworkCore;
using Orders.Api.Contracts;
using Orders.Api.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ecommerce.Contracts.Orders;
namespace Orders.Api.Services;

using System.Diagnostics;
public sealed class OrderCancellationService(OrdersDbContext db,
IHttpClientFactory httpClientFactory,
ServiceTokenProvider serviceTokenProvider)
{
    public async Task<IResult> ProcessAsync(
    Guid orderId,
    CancellationToken cancellationToken)
    {
        // Load the order using both order ID missing → 404.
        // Load the order by ID; customer ownership is checked by the endpoint.
        var order = await db.Orders
                 .Where(o => o.Id == orderId)
                 .Select(o => new
                 {
                     o.Id,
                     o.CustomerId,
                     o.Status,
                     o.PaymentStatus,
                 })
                 .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
        {
            return Results.NotFound();
        }

        // Already Cancelled → 200, returning order ID and status
        if (order.Status == OrderStatus.Cancelled)
        {
            return Results.Ok(new { orderId = order.Id, status = order.Status });
        }

        // Anything except PendingCancellation → 409.
        if(order.Status != OrderStatus.PendingCancellation)
        {
            return Results.Conflict();
        }

        
        try
        {
            // Obtain Orders' service token for downstream internal calls.
            var accessToken = await serviceTokenProvider.GetTokenAsync(cancellationToken);

            var paymentClient = httpClientFactory.CreateClient("Payments");

            using var request = new HttpRequestMessage(
                            HttpMethod.Post,
                            $"internal/orders/{orderId}/payment-gate/close");

            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await paymentClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var payload = await response.Content.ReadFromJsonAsync<PaymentGateCloseResponse>(cancellationToken);

                if (payload is null || payload.OrderId != orderId || payload.IsClosed != true)
                {
                    return Results.Json(
                        new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "InvalidPaymentsResponse" },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                var inventoryClient = httpClientFactory.CreateClient("Inventory");

                using var releaseRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"stock/reservations/by-order/{orderId}/release");

                releaseRequest.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);

                using var releaseResponse = await inventoryClient.SendAsync(
                    releaseRequest, cancellationToken);

                if (releaseResponse.StatusCode != HttpStatusCode.OK)
                {
                    // Keep PendingCancellation so a later retry can finish.
                    return Results.Json(
                        new
                        {
                            orderId,
                            status = OrderStatus.PendingCancellation,
                            reason = "InventoryReleaseFailed"
                        },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                var releasePayload =
                    await releaseResponse.Content
                        .ReadFromJsonAsync<StockReservationReleaseResponse>(
                            cancellationToken: cancellationToken);

                if (releasePayload is null ||
                    releasePayload.ReservationId == Guid.Empty ||
                    releasePayload.Status != "Released")
                {
                    return Results.Json(
                        new
                        {
                            orderId,
                            status = OrderStatus.PendingCancellation,
                            reason = "InvalidInventoryResponse"
                        },
                        statusCode: StatusCodes.Status502BadGateway);
                }

                await using var transaction = await db.Database
                    .BeginTransactionAsync(cancellationToken);

                var rowsAffected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "Orders"
                    SET "Status" = {(int)OrderStatus.Cancelled}
                    WHERE "Id" = {orderId}
                        AND "Status" = {(int)OrderStatus.PendingCancellation}
                        AND "PaymentStatus" = {(int)OrderPaymentStatus.Unpaid}
                    """, cancellationToken);

                if(rowsAffected == 1)
                {
                    var cancelledAtUtc = DateTimeOffset.UtcNow;
                    cancelledAtUtc = cancelledAtUtc.AddTicks(
                        -(cancelledAtUtc.Ticks % 10));

                    var orderCancelledEvent = new OrderCancelled(
                        EventId: Guid.NewGuid(),
                        OrderId: orderId,
                        CustomerId: order.CustomerId,
                        CancelledAtUtc: cancelledAtUtc);

                    var currentActivity = Activity.Current;

                    var outboxMessage = new OutboxMessage
                    {
                        Id = orderCancelledEvent.EventId,
                        Type = "orders.order-cancelled.v1",
                        Payload = JsonSerializer.Serialize(orderCancelledEvent),
                        OccurredAtUtc = cancelledAtUtc,
                        TraceParent = currentActivity?.IdFormat == ActivityIdFormat.W3C
                            ? currentActivity.Id
                            : null,
                        TraceState = currentActivity?.IdFormat == ActivityIdFormat.W3C
                            ? currentActivity.TraceStateString
                            : null
                    };

                    db.OutboxMessages.Add(outboxMessage);

                    await db.SaveChangesAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);

                // Return the actual persisted state.
                var updatedOrder = await db.Orders
                    .AsNoTracking()
                    .Where(o => o.Id == orderId)
                    .Select(o => new { o.Id, o.Status })
                    .SingleOrDefaultAsync(cancellationToken);

                if (updatedOrder is null)
                {
                    return Results.NotFound();
                }

                return updatedOrder.Status switch
                {
                    OrderStatus.Cancelled => Results.Ok(
                        new { orderId = updatedOrder.Id, status = updatedOrder.Status }),

                    OrderStatus.PendingCancellation => Results.Json(
                        new { orderId = updatedOrder.Id, status = updatedOrder.Status },
                        statusCode: StatusCodes.Status202Accepted),

                    _ => Results.Conflict(
                        new { orderId = updatedOrder.Id, status = updatedOrder.Status })
                };
            }
            
            if(response.StatusCode == HttpStatusCode.Conflict)
            {
                var payload = await response.Content.ReadFromJsonAsync<PaymentGateCloseResponse>(cancellationToken);

                if (payload is null || payload.OrderId != orderId || string.IsNullOrWhiteSpace(payload.Reason))
                {
                    return Results.Json(
                        new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "InvalidPaymentsResponse" },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                if(payload.Reason == "PaymentPending")
                {
                    return Results.Json(
                        new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = payload.Reason },
                        statusCode: StatusCodes.Status202Accepted);
                }
                if (payload.Reason == "PaymentSucceeded")
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "Orders"
                        SET "Status" = {(int)OrderStatus.Confirmed}
                        WHERE "Id" = {orderId}
                          AND "Status" = {(int)OrderStatus.PendingCancellation}
                        """, cancellationToken);

                    var savedOrder = await db.Orders
                        .AsNoTracking()
                        .Where(o => o.Id == orderId)
                        .Select(o => new { o.Id, o.Status })
                        .SingleOrDefaultAsync(cancellationToken);

                    if (savedOrder is null)
                    {
                        return Results.NotFound();
                    }

                    return Results.Conflict(new
                    {
                        orderId = savedOrder.Id,
                        status = savedOrder.Status,
                        reason = payload.Reason
                    });
                }
                return Results.Json(
                    new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "UnexpectedConflictReason" },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            return Results.Json(
                new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "UnexpectedPaymentsStatus" },
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (JsonException)
        {
            return Results.Json(
                new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "MalformedDependencyResponse" },
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Json(
                new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "CancellationDependencyRequestFailed" },
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Json(
                new { orderId = order.Id, status = OrderStatus.PendingCancellation, reason = "CancellationDependencyTimeout" },
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}