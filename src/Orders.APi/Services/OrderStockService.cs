using Microsoft.EntityFrameworkCore;
using Orders.Api.Contracts;
using Orders.Api.Data;
namespace Orders.Api.Services;

public sealed class OrderStockService(OrdersDbContext db, IHttpClientFactory httpClientFactory)
{
    public async Task<IResult> ReserveStockAsync(Order order)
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
        var reservationRequest = new CreateStockReservationRequest(
        order.Id,
        order.Lines
        .Select(line => new StockReservationLineRequest(line.ProductId, line.Quantity))
        .ToList());

        try
        {
            using var inventoryClient = httpClientFactory.CreateClient("Inventory");
            using var inventoryResponse = await inventoryClient.PostAsJsonAsync(
                "stock/reservations",
                reservationRequest
                );

            if (inventoryResponse.IsSuccessStatusCode)
            {

                 await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "Orders" 
                        SET "Status" = {(int)OrderStatus.Confirmed}
                        WHERE "Id" = {order.Id}
                        AND "Status" = {(int)OrderStatus.PendingStock};
                    """);

                await db.Entry(order).ReloadAsync();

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
                    """);

                await db.Entry(order).ReloadAsync();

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
        catch (OperationCanceledException)
        {
            return Results.Json(new
            {
                orderId = order.Id,
                status = order.Status
            }, statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}

    