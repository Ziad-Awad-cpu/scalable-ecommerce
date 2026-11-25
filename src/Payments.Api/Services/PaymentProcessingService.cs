using Microsoft.EntityFrameworkCore;
using Payments.Api.Data;
using Payments.Api.Providers;

namespace Payments.Api.Services;

public sealed class PaymentProcessingService(
    PaymentsDbContext db,
    IPaymentProvider paymentProvider)
{
    public async Task<IResult> ProcessAsync(PaymentAttempt existingAttempt, CancellationToken cancellationToken)
    {
        PaymentAttemptStatus providerStatus;

        using var providerTimeout =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        providerTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            providerStatus = await paymentProvider.ChargeAsync(
               existingAttempt.Id,
               existingAttempt.Amount,
               existingAttempt.Currency,
                providerTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                  providerTimeout.IsCancellationRequested)
        {
            return Results.Json(new
            {
                attemptId = existingAttempt.Id,
                orderId = existingAttempt.OrderId,
                status = existingAttempt.Status
            }, statusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (providerStatus is PaymentAttemptStatus.Succeeded or PaymentAttemptStatus.Declined)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "PaymentAttempts"
                SET "Status" = {(int)providerStatus}
                WHERE "Id" = {existingAttempt.Id}
                AND "Status" = {(int)PaymentAttemptStatus.Pending}
               """, cancellationToken);
        }

        await db.Entry(existingAttempt).ReloadAsync(cancellationToken);

        var responseStatus = existingAttempt.Status switch
        {
            PaymentAttemptStatus.Succeeded => StatusCodes.Status200OK,
            PaymentAttemptStatus.Declined => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status202Accepted
        };

        return Results.Json(new
        {
            attemptId = existingAttempt.Id,
            orderId = existingAttempt.OrderId,
            amount = existingAttempt.Amount,
            currency = existingAttempt.Currency,
            status = existingAttempt.Status
        }, statusCode: responseStatus);

    }
}