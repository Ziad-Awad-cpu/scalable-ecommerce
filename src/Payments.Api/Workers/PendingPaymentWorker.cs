using Microsoft.EntityFrameworkCore;
using Payments.Api.Data;
using Payments.Api.Services;

namespace Payments.Api.Workers;

public sealed class PendingPaymentWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<PendingPaymentWorker> logger) : BackgroundService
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

                    var paymentService = scope.ServiceProvider
                        .GetRequiredService<PaymentProcessingService>();

                    var attempts = await db.PaymentAttempts
                        .Where(a => a.Status == PaymentAttemptStatus.Pending)
                        .OrderBy(a => a.CreatedAtUtc)
                        .ThenBy(a => a.Id)
                        .Take(10)
                        .ToListAsync(stoppingToken);

                    foreach (var attempt in attempts)
                    {
                        stoppingToken.ThrowIfCancellationRequested();

                        await paymentService.ProcessAsync(attempt, stoppingToken);

                        logger.LogInformation(
                            "Payment recovery attempted for attempt {AttemptId}",
                            attempt.Id);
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
                        exception, "Pending payment recovery batch failed");
                }
            }
        }
        catch (OperationCanceledException)
     when (stoppingToken.IsCancellationRequested)
        {

        }
    }
}