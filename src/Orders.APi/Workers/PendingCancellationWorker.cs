using Microsoft.EntityFrameworkCore;
using Orders.Api.Data;
using Orders.Api.Services;

namespace Orders.Api.Workers;

public sealed class PendingCancellationWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<PendingCancellationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ProcessBatchAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Failed to process pending cancellations.");
                }
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
            // Normal application shutdown.
        }
    }

    private async Task ProcessBatchAsync(
        CancellationToken stoppingToken)
    {
        List<Guid> orderIds;

        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<OrdersDbContext>();

            orderIds = await db.Orders
                .AsNoTracking()
                .Where(o => o.Status == OrderStatus.PendingCancellation)
                .OrderBy(o => o.CreatedAtUtc)
                .ThenBy(o => o.Id)
                .Select(o => o.Id)
                .Take(10)
                .ToListAsync(stoppingToken);
        }

        foreach (var orderId in orderIds)
        {
            stoppingToken.ThrowIfCancellationRequested();

            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();

                var service = scope.ServiceProvider
                    .GetRequiredService<OrderCancellationService>();

                // The worker does not send the HTTP result to a customer.
                // Persisted order state determines whether another retry is needed.
                await service.ProcessAsync(orderId, stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Failed to process cancellation for order {OrderId}.",
                    orderId);
            }
        }
    }
}