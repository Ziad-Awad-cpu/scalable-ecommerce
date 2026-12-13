using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Data;

namespace Notifications.Worker.Services;

public sealed class NotificationDeliveryReviewService(NotificationsDbContext db)
{
    private const string RetryWindowExpiredReason = "RetryWindowExpired";

    public async Task<int> MarkExpiredAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var maxFirstAttemptAgeCutoff = now.AddHours(-23);

        // Atomically flag unsent deliveries that have passed the 23-hour retry window
        // and are not actively leased by another worker.
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NotificationDeliveries"
            SET "ReviewRequiredAtUtc" = {now},
                "ReviewReason" = {RetryWindowExpiredReason},
                "LeaseId" = NULL,
                "LeaseExpiresAtUtc" = NULL
            WHERE "SentAtUtc" IS NULL
              AND "ReviewRequiredAtUtc" IS NULL
              AND "FirstAttemptAtUtc" IS NOT NULL
              AND "FirstAttemptAtUtc" <= {maxFirstAttemptAgeCutoff}
              AND ("LeaseId" IS NULL OR "LeaseExpiresAtUtc" IS NULL OR "LeaseExpiresAtUtc" <= {now})
            """, cancellationToken);
    }
}