namespace Payments.Api.Data;

public sealed class PaymentAttempt
{
    public Guid Id { get; set; }

    public Guid OrderId { get; set; }

    public decimal Amount { get; set; }

    public required string Currency { get; set; }

    public PaymentAttemptStatus Status { get; set; } = PaymentAttemptStatus.Pending;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? OrderNotifiedAtUtc { get; set; }

    public DateTimeOffset? NextOrderNotificationAtUtc { get; set; }
}