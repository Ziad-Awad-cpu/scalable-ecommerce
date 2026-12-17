using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Notifications.Worker.Data;
using System.Diagnostics;
namespace Notifications.Worker.Services;

public sealed class NotificationDeliveryProcessor(
    NotificationsDbContext db,
    IEmailSender emailSender,
    ICustomerEmailResolver customerEmailResolver)
{
    private const int MaxErrorLength = 2000;

    public const string ActivitySourceName = "Notifications.Worker.Deliveries";

    private static readonly ActivitySource Activities =
        new(ActivitySourceName);

    public async Task ProcessAsync(
        Guid deliveryId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();





        var existing = await db.NotificationDeliveries
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == deliveryId, cancellationToken);

        if (existing is null)
        {
            throw new InvalidOperationException($"Notification delivery {deliveryId} was not found.");
        }

        ActivityContext.TryParse(
            existing.TraceParent,
            existing.TraceState,
            isRemote: true,
            context: out var parentContext);

        // Start an internal trace span linked to any persisted parent trace context
        using var activity = Activities.StartActivity(
            "notification.process",
            ActivityKind.Internal,
            parentContext);


        activity?.SetTag(
            "notification.delivery.id",
            deliveryId.ToString());

        if (existing.SentAtUtc is not null)
        {
            // Email has already been sent; DO NOT SEND ANOTHER
            activity?.SetTag("notification.outcome", "already_sent");
            return;
        }

        if(existing.ReviewRequiredAtUtc is not null)
        {
            // Delivery is flagged for manual review; do not send automatically
            activity?.SetTag("notification.outcome", "review_required");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var leaseId = Guid.NewGuid();
        var leaseExpiresAtUtc = now.AddMinutes(1);
        var maxFirstAttemptAgeCutoff = now.AddHours(-23);

        var claimedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NotificationDeliveries"
            SET "LeaseId" = {leaseId},
                "LeaseExpiresAtUtc" = {leaseExpiresAtUtc},
                "FirstAttemptAtUtc" = COALESCE("FirstAttemptAtUtc", {now}),
                "AttemptCount" = "AttemptCount" + 1
            WHERE "Id" = {deliveryId}
              AND "SentAtUtc" IS NULL
              AND ("LeaseId" IS NULL OR "LeaseExpiresAtUtc" IS NULL OR "LeaseExpiresAtUtc" <= {now})
              AND ("NextAttemptAtUtc" IS NULL OR "NextAttemptAtUtc" <= {now})
              AND ("FirstAttemptAtUtc" IS NULL OR "FirstAttemptAtUtc" > {maxFirstAttemptAgeCutoff})
              AND "ReviewRequiredAtUtc" IS NULL
            """, cancellationToken);

        if (claimedRows != 1)
        {
            activity?.SetTag("notification.outcome", "not_claimed");
            return;
        }

        var delivery = await db.NotificationDeliveries
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Id == deliveryId && x.LeaseId == leaseId,
                cancellationToken);

        if (delivery is null)
        {
            return;
        }

        if (delivery.SentAtUtc is not null)
        {
            activity?.SetTag("notification.outcome", "already_sent");
            return;
        }

        if (delivery.LeaseExpiresAtUtc is null ||
            delivery.LeaseExpiresAtUtc <= DateTimeOffset.UtcNow.AddSeconds(15))
        {
            return;
        }

        string providerEmailId;

        try
        {
            if (delivery.RecipientEmail is null)
            {
                var recipientEmail = await customerEmailResolver
                    .ResolveVerifiedEmailAsync(delivery.CustomerId, cancellationToken);

                var snapshotAtUtc = DateTimeOffset.UtcNow;

                var savedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "NotificationDeliveries"
                    SET "RecipientEmail" = {recipientEmail}
                    WHERE "Id" = {deliveryId}
                    AND "LeaseId" = {leaseId}
                    AND "LeaseExpiresAtUtc" > {snapshotAtUtc}
                    AND "SentAtUtc" IS NULL
                    AND "ReviewRequiredAtUtc" IS NULL
                    AND "RecipientEmail" IS NULL
                    """, cancellationToken);

                if (savedRows != 1)
                {
                    return;
                }

                delivery.RecipientEmail = recipientEmail;
            }

                // Resolving the customer may have taken time.
                if (delivery.LeaseExpiresAtUtc is null ||
                    delivery.LeaseExpiresAtUtc <= DateTimeOffset.UtcNow.AddSeconds(15))
                {
                    return;
                }
         
            providerEmailId = await emailSender.SendOrderCancelledAsync(delivery, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Propagate host/application shutdown immediately without scheduling a retry
            throw;
        }

        catch (CustomerEmailUnavailableException ex)
        {
            var reviewRequiredAtUtc = DateTimeOffset.UtcNow;
            var reviewReason = ex.Reason.ToString();
            var errorMessage = Truncate(ex.Message, MaxErrorLength);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "NotificationDeliveries"
                SET "ReviewRequiredAtUtc" = {reviewRequiredAtUtc},
                    "ReviewReason" = {reviewReason},
                    "LastError" = {errorMessage},
                    "NextAttemptAtUtc" = NULL,
                    "LeaseId" = NULL,
                    "LeaseExpiresAtUtc" = NULL
                WHERE "Id" = {deliveryId}
                  AND "LeaseId" = {leaseId}
                  AND "SentAtUtc" IS NULL
                """, cancellationToken);

            activity?.SetTag("notification.outcome", "review_required");
            activity?.SetTag("notification.review.reason", ex.Reason.ToString());
            return;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", ex.GetType().FullName);

            var nextAttemptAtUtc = DateTimeOffset.UtcNow.AddMinutes(1);
            var errorMessage = Truncate(ex.Message, MaxErrorLength);

            var retryRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NotificationDeliveries"
            SET "LastError" = {errorMessage},
                "NextAttemptAtUtc" = {nextAttemptAtUtc},
                "LeaseId" = NULL,
                "LeaseExpiresAtUtc" = NULL
            WHERE "Id" = {deliveryId}
              AND "LeaseId" = {leaseId}
              AND "SentAtUtc" IS NULL
            """, cancellationToken);

            activity?.SetTag(
                "notification.outcome",
                retryRows == 1 ? "retry_scheduled" : "claim_lost");
            throw;
        }

        // Kept outside the sender's try/catch so a post-send DB error does not look like a send failure.
        var sentAtUtc = DateTimeOffset.UtcNow;

        var updatedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "NotificationDeliveries"
            SET "ProviderEmailId" = {providerEmailId},
                "SentAtUtc" = {sentAtUtc},
                "LastError" = NULL,
                "NextAttemptAtUtc" = NULL,
                "LeaseId" = NULL,
                "LeaseExpiresAtUtc" = NULL
            WHERE "Id" = {deliveryId}
              AND "LeaseId" = {leaseId}
              AND "SentAtUtc" IS NULL
            """, cancellationToken);

        if (updatedRows == 0)
        {
            throw new InvalidOperationException(
                $"Provider '{providerEmailId}' accepted email for delivery {deliveryId}, " +
                $"but the delivery could not be marked sent because lease '{leaseId}' was no longer owned.");
        }
        activity?.SetTag("notification.outcome", "sent");
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength];
    }
}