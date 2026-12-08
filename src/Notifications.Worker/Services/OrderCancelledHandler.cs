using Ecommerce.Contracts.Orders;
using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Data;

namespace Notifications.Worker.Services;

public sealed class OrderCancelledHandler(NotificationsDbContext db)
{
    public async Task HandleAsync(
        OrderCancelled message,
        CancellationToken cancellationToken)
    {
        var deliveryId = Guid.NewGuid();
        var createdAtUtc = DateTimeOffset.UtcNow;



        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "NotificationDeliveries" (
                "Id",
                "EventId",
                "OrderId",
                "CustomerId",
                "OccurredAtUtc",
                "CreatedAtUtc",
                "SentAtUtc",
                "AttemptCount",
                "LastError",
                "NextAttemptAtUtc")
            VALUES (
                {deliveryId},
                {message.EventId},
                {message.OrderId},
                {message.CustomerId},
                {message.CancelledAtUtc.ToUniversalTime()},
                {createdAtUtc},
                NULL,
                {0},
                NULL,
                NULL)
            ON CONFLICT ("EventId") DO NOTHING
            """, cancellationToken);
    }
}