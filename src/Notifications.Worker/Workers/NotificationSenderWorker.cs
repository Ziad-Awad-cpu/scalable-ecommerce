using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Data;
using Notifications.Worker.Services;

namespace Notifications.Worker.Workers;

public sealed class NotificationSenderWorker(IServiceScopeFactory scopeFactory,
    ILogger<NotificationSenderWorker> logger) : BackgroundService
{

    private const int BatchSize = 10;
    private const string RetryWindowExpiredReason = "RetryWindowExpired";
    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        // Run every 10 seconds
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        try
        {
            do
            {
                await ProcessBatchAsync(cancellationToken);
            }

            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal host shutdown
        }
    }

    private async Task ProcessBatchAsync(CancellationToken cancellationToken)
    {
        List<Guid> deliveryIds;

        try
        {
            var now = DateTimeOffset.UtcNow;
            var maxFirstAttemptAgeCutoff = now.AddHours(-23);

            await using var queryScope = scopeFactory.CreateAsyncScope();
            var db = queryScope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            var reviewService = queryScope.ServiceProvider.GetRequiredService<NotificationDeliveryReviewService>();


            var flaggedCount = await reviewService.MarkExpiredAsync(now, cancellationToken);

            if (flaggedCount > 0)
            {
                logger.LogWarning("Marked {Count} notification deliveries for review because their retry window expired.",
                    flaggedCount);
            }

            deliveryIds = await db.NotificationDeliveries
                .AsNoTracking()
                .Where(x =>
                    x.SentAtUtc == null &&
                    x.ReviewRequiredAtUtc == null &&
                    (x.NextAttemptAtUtc == null || x.NextAttemptAtUtc <= now) &&
                    (x.LeaseId == null || x.LeaseExpiresAtUtc == null || x.LeaseExpiresAtUtc <= now) &&
                    (x.FirstAttemptAtUtc == null || x.FirstAttemptAtUtc > maxFirstAttemptAgeCutoff))
                .OrderBy(x => x.NextAttemptAtUtc ?? x.CreatedAtUtc)
                .ThenBy(x => x.Id)
                .Select(x => x.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch(Exception ex)
        {
            logger.LogError(ex, "Failed to query pending notification deliveries.");
            return;
        }

        foreach (var deliveryId in deliveryIds)
        {
            cancellationToken.ThrowIfCancellationRequested();


            try
            {
                await using var itemScope = scopeFactory.CreateAsyncScope();
                var processor = itemScope.ServiceProvider.GetRequiredService<NotificationDeliveryProcessor>();

                await processor.ProcessAsync(deliveryId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to process notification delivery {DeliveryId}.",
                    deliveryId);
            }
        }
    }
}