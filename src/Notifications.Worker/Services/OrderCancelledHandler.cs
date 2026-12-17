using System.Diagnostics;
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

        var currentActivity = Activity.Current;

        var traceParent = currentActivity?.IdFormat == ActivityIdFormat.W3C
            ? currentActivity.Id
            : null;

        var traceState = currentActivity?.IdFormat == ActivityIdFormat.W3C
            ? currentActivity.TraceStateString
            : null;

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
                "NextAttemptAtUtc",
                "TraceParent",
                "TraceState")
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
                NULL,
                {traceParent},
                {traceState})
            ON CONFLICT ("EventId") DO NOTHING
            """, cancellationToken);
    }
}