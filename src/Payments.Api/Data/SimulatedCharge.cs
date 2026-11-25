namespace Payments.Api.Data;

public sealed class SimulatedCharge
{
    public Guid AttemptId { get; set; }

    public decimal Amount { get; set; }

    public required string Currency { get; set; }

    public PaymentAttemptStatus Status { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}