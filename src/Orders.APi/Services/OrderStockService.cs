using Microsoft.EntityFrameworkCore;
using Orders.Api.Contracts;
using Orders.Api.Data;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Orders.Api.Services;

public sealed class OrderStockService(OrdersDbContext db, IHttpClientFactory httpClientFactory, 
    ServiceTokenProvider serviceTokenProvider)

{
    public async Task<IResult> ReserveStockAsync(
        Order order,
        CancellationToken cancellationToken = default)
    {
        if(order.Status == OrderStatus.Confirmed)
        {
            return Results.Json(new
            {
                orderId = order.Id,
                status = order.Status
            }, statusCode: StatusCodes.Status200OK);
        }
        if(order.Status == OrderStatus.Rejected)
        {
            return Results.Json(new
            {
                orderId = order.Id,
                status = order.Status
            }, statusCode: StatusCodes.Status409Conflict);
        }
        if (order.Status == OrderStatus.PendingCancellation)
        {
            return Results.Json(
                new { orderId = order.Id, status = order.Status },
                statusCode: StatusCodes.Status202Accepted);
        }

        if (order.Status != OrderStatus.PendingStock)
        {
            // Cancelled orders and any other state cannot reserve stock.
            return Results.Conflict(new
            {
                orderId = order.Id,
                status = order.Status
            });
        }
        var reservationRequest = new CreateStockReservationRequest(
        order.Id,
        order.Lines
        .Select(line => new StockReservationLineRequest(line.ProductId, line.Quantity))
        .ToList());

        try
        {
            var accessToken = await serviceTokenProvider.GetTokenAsync(cancellationToken);

            using var inventoryClient = httpClientFactory.CreateClient("Inventory");
            using var request = new HttpRequestMessage(HttpMethod.Post, "stock/reservations")
            {
                Content = JsonContent.Create(reservationRequest)
            };

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var inventoryResponse = await inventoryClient.SendAsync(
                request,
                cancellationToken
                );

            if (inventoryResponse.IsSuccessStatusCode)
            {

                 await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "Orders" 
                        SET "Status" = {(int)OrderStatus.Confirmed}
                        WHERE "Id" = {order.Id}
                        AND "Status" = {(int)OrderStatus.PendingStock};
                    """, cancellationToken);

                await db.Entry(order).ReloadAsync(cancellationToken);

                if (order.Status == OrderStatus.Rejected)
                {
                    return Results.Json(new
                    {
                        orderId = order.Id,
                        status = order.Status
                    }, statusCode: StatusCodes.Status409Conflict);
                }

                return Results.Ok(new
                {
                    orderId = order.Id,
                    status = order.Status
                });
            }

            if (inventoryResponse.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                    await db.Database.ExecuteSqlInterpolatedAsync($""" 
                    UPDATE "Orders" 
                    SET "Status" = {(int)OrderStatus.Rejected}
                    WHERE "Id" = {order.Id}
                    AND "Status" = {(int)OrderStatus.PendingStock}
                    """, cancellationToken);

                await db.Entry(order).ReloadAsync(cancellationToken);

                    return Results.Json(new
                    {
                        orderId = order.Id,
                        status = order.Status
                    }, statusCode: order.Status == OrderStatus.Confirmed
                        ? StatusCodes.Status200OK
                        : StatusCodes.Status409Conflict);
                
            }

            return Results.Json(
                new
                {
                    orderId = order.Id,
                    status = order.Status
                },
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Json(new
            {
                orderId = order.Id,
                status = order.Status
            }, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new
            {
                orderId = order.Id,
                status = order.Status
            }, statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}

    