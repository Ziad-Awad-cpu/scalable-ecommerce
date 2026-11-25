using Payments.Api.Data;

namespace Payments.Api.Providers;

using Microsoft.EntityFrameworkCore;

using Npgsql;
public sealed class SimulatedPaymentProvider(IServiceScopeFactory scopeFactory,
                                              IConfiguration configuration) : IPaymentProvider
{
    public async Task<PaymentAttemptStatus> ChargeAsync(
        Guid attemptId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using var scope = scopeFactory.CreateAsyncScope();

        var db = scope.ServiceProvider
                 .GetRequiredService<PaymentsDbContext>();

        var existingCharge = await db.SimulatedCharges.SingleOrDefaultAsync(charge => charge.AttemptId == attemptId, cancellationToken);

        if(existingCharge is not null)
        {
            if (existingCharge.Amount != amount ||
                    !string.Equals(existingCharge.Currency, currency,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Simulated charge '{attemptId}' already exists with amount {existingCharge.Amount} {existingCharge.Currency}, " +
                    $"which does not match requested amount {amount} {currency}.");
            }
            return existingCharge.Status;
        }
        var outcome = configuration["SimulatedPayments:Outcome"];

        var simulatedStatus = outcome switch
        {
            "Succeeded" => PaymentAttemptStatus.Succeeded,
            "Declined" => PaymentAttemptStatus.Declined,
            _ => throw new InvalidOperationException(
                $"Unsupported SimulatedPayments:Outcome value '{outcome}'. Expected 'Succeeded' or 'Declined'.")
        };

        var charge = new SimulatedCharge {
            AttemptId = attemptId,
            Amount = amount,
            Currency = currency,
            Status = simulatedStatus,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        try
        {
             db.SimulatedCharges.Add(charge);
            await db.SaveChangesAsync(cancellationToken);
        }

        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pgEx &&
            string.Equals(pgEx.ConstraintName, "PK_SimulatedCharges", StringComparison.OrdinalIgnoreCase))
        {
            db.ChangeTracker.Clear();

             var persistedCharge = await db.SimulatedCharges
                .SingleAsync(saved => saved.AttemptId == attemptId, cancellationToken);
            if (persistedCharge.Amount != amount ||
                !string.Equals(persistedCharge.Currency, currency, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Simulated charge '{attemptId}' already exists with amount {persistedCharge.Amount} {persistedCharge.Currency}, " +
                    $"which does not match requested amount {amount} {currency}.");
            }

            return persistedCharge.Status;
        }

        return charge.Status; 
    }
}