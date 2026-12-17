using System.Text.Json;
using Ecommerce.Contracts.Orders;
using Microsoft.EntityFrameworkCore;
using Orders.Api.Data;
using Orders.Api.Services;
using System.Diagnostics;

namespace Orders.Api.Workers;

public sealed class OutboxPublisherWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxPublisherWorker> logger) : BackgroundService
{
    private const string OrderCancelledEventType = "orders.order-cancelled.v1";
    private const int MaxErrorLength = 2000;

    public const string ActivitySourceName = "Orders.Api.Outbox";

    private static readonly ActivitySource Activities =
        new(ActivitySourceName);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run every 5 seconds.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;

                    await using var scope = scopeFactory.CreateAsyncScope();
                    var dbContext = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();
                    var publisher = scope.ServiceProvider.GetRequiredService<IOrderEventPublisher>();

                    var batch = await dbContext.OutboxMessages
                        .AsNoTracking()
                        .Where(x =>
                            x.PublishedAtUtc == null &&
                            (x.NextAttemptAtUtc == null || x.NextAttemptAtUtc <= now))
                        .OrderBy(x => x.OccurredAtUtc)
                        .ThenBy(x => x.Id)
                        .Take(10)
                        .ToListAsync(stoppingToken);

                    logger.LogInformation(
                        "Selected {Count} pending outbox messages for publishing.",
                        batch.Count);

                    foreach (var messageRow in batch)
                    {
                        var parentContext = default(ActivityContext);

                        if (!string.IsNullOrWhiteSpace(messageRow.TraceParent))
                        {
                            ActivityContext.TryParse(
                                messageRow.TraceParent,
                                messageRow.TraceState,
                                isRemote: true,
                                context: out parentContext
                                );
                        }
                            using var activity = Activities.StartActivity(
                                "outbox.publish",
                                ActivityKind.Producer,
                                parentContext
                                );

                        activity?.SetTag("messaging.message.id", messageRow.Id.ToString());
                        activity?.SetTag("outbox.message.type", messageRow.Type);

                        try
                        {
                            if (!string.Equals(messageRow.Type, OrderCancelledEventType, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"Unsupported outbox message type '{messageRow.Type}' for outbox message {messageRow.Id}.");
                            }

                            var eventPayload = JsonSerializer.Deserialize<OrderCancelled>(messageRow.Payload);

                            if (eventPayload is null ||
                                eventPayload.EventId != messageRow.Id ||
                                eventPayload.OrderId == Guid.Empty ||
                                eventPayload.CustomerId == Guid.Empty ||
                                eventPayload.EventId == Guid.Empty ||
                                eventPayload.CancelledAtUtc == default)
                            {
                                throw new InvalidOperationException(
                                    $"Invalid OrderCancelled payload for outbox message {messageRow.Id}.");
                            }

                            await publisher.PublishAsync(eventPayload, stoppingToken);

                            var publishedAtUtc = DateTimeOffset.UtcNow;

                            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                                UPDATE "OutboxMessages"
                                SET "PublishedAtUtc" = {publishedAtUtc},
                                    "AttemptCount" = "AttemptCount" + 1,
                                    "LastError" = NULL,
                                    "NextAttemptAtUtc" = NULL
                                WHERE "Id" = {messageRow.Id}
                                  AND "PublishedAtUtc" IS NULL
                                """, stoppingToken);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            // Propagate host shutdown immediately without recording a failed attempt.
                            throw;
                        }
                        catch (Exception ex)
                        {
                            activity?.SetStatus(ActivityStatusCode.Error);
                            activity?.SetTag("error.type", ex.GetType().FullName);

                            var failedAtUtc = DateTimeOffset.UtcNow;
                            var nextAttemptAtUtc = failedAtUtc.AddSeconds(30);
                            var errorMessage = Truncate(ex.Message, MaxErrorLength);

                            logger.LogError(
                                ex,
                                "Failed to publish outbox message {OutboxId} (Type: {Type}, Attempt: {NextAttempt}). Retrying at {NextAttemptAtUtc}.",
                                messageRow.Id,
                                messageRow.Type,
                                messageRow.AttemptCount + 1,
                                nextAttemptAtUtc);

                            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                                UPDATE "OutboxMessages"
                                SET "AttemptCount" = "AttemptCount" + 1,
                                    "LastError" = {errorMessage},
                                    "NextAttemptAtUtc" = {nextAttemptAtUtc}
                                WHERE "Id" = {messageRow.Id}
                                  AND "PublishedAtUtc" IS NULL
                                """, stoppingToken);
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Shutdown requested mid-batch; exit cleanly to the outer handler.
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Error occurred while processing pending outbox messages.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful host shutdown.
            logger.LogInformation("Outbox publisher worker stopping.");
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength];
    }
}