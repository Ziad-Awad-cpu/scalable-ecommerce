using Payments.Api.Data;
namespace Payments.Api.Providers;

public interface IPaymentProvider
{
    Task<PaymentAttemptStatus> ChargeAsync(
        Guid attemptId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken
        );
}