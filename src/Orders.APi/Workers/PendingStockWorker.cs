using Microsoft.EntityFrameworkCore;
using Orders.Api.Data;
using Orders.Api.Services;

namespace Orders.Api.Workers;

public sealed class PendingStockWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<PendingStockWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();

                    var db = scope.ServiceProvider
                        .GetRequiredService<OrdersDbContext>();

                    var stockService = scope.ServiceProvider
                        .GetRequiredService<OrderStockService>();

                    var orders = await db.Orders
                        .Where(o => o.Status == OrderStatus.PendingStock)
                        .OrderBy(o => o.CreatedAtUtc)
                        .ThenBy(o => o.Id)
                        .Take(10)
                        .Include(o => o.Lines)
                        .ToListAsync(stoppingToken);

                    foreach (var order in orders)
                    {
                        stoppingToken.ThrowIfCancellationRequested();

                        await stockService.ReserveStockAsync(order);

                        logger.LogInformation(
                            "Stock recovery attempted for order {OrderId}",
                            order.Id);
                    }
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception, "Pending stock recovery batch failed");
                }
            }
        }
        catch (OperationCanceledException)
     when (stoppingToken.IsCancellationRequested)
        {

        }
    }
}