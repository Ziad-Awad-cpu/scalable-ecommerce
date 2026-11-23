using Microsoft.EntityFrameworkCore;
using Orders.Api.Data;

namespace Orders.Api.Endpoints;

public static class OrderEnpoints
{
    public static void MapOrderEndpoints(this WebApplication app)
    {
        app.MapGet("/orders/{orderId:guid}", async (Guid orderId, OrdersDbContext db) => {
            var customerId = Guid.Parse("22222222-2222-2222-2222-222222222222");

            var order = await db.Orders
                .Where(o => o.Id == orderId && o.CustomerId == customerId)
                .Select(o => new
                {
                    o.Id,
                    o.CreatedAtUtc,
                    o.Status,
                    Lines = o.Lines.Select(l => new
                    {
                        l.ProductName,
                        l.Quantity,
                        l.UnitPrice,
                        l.Currency
                    })
                })
                .FirstOrDefaultAsync();

            if (order is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(order);
        });
    } 
}