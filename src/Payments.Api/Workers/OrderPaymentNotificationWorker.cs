using Microsoft.EntityFrameworkCore;
using Payments.Api.Data;
using Payments.Api.Services;

namespace Payments.Api.Workers;

public sealed class OrderPaymentNotificationWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<OrderPaymentNotificationWorker> logger) : BackgroundService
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
                        .GetRequiredService<PaymentsDbContext>();

                    var notificationService = scope.ServiceProvider
                        .GetRequiredService<OrderPaymentNotificationService>();

                    var attempts = await db.PaymentAttempts
                        .AsNoTracking()
                        .Where(a =>
                            a.Status == PaymentAttemptStatus.Succeeded &&
                            a.OrderNotifiedAtUtc == null)
                        .OrderBy(a => a.CreatedAtUtc)
                        .ThenBy(a => a.Id)
                        .Take(10)
                        .ToListAsync(stoppingToken);

                    foreach (var attempt in attempts)
                    {
                        try
                        {
                            await notificationService.NotifyAsync(
                                attempt, stoppingToken);
                        }
                        catch (OperationCanceledException)
                            when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            logger.LogError(exception,
                                "Order notification failed for attempt {AttemptId}",
                                attempt.Id);
                        }
                    }
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception,
                        "Order payment notification batch failed");
                }
            }
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
            // Normal application shutdown.
        }
    }
}