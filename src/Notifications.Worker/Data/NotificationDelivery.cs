namespace Notifications.Worker.Data;

public sealed class NotificationDelivery
{
    public Guid Id { get; set; }
    public Guid EventId { get; set; }
    public Guid OrderId { get; set; }
    public Guid CustomerId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? SentAtUtc { get; set; }

    public int AttemptCount { get; set; }
    public string? LastError { get; set; }

    public string? ProviderEmailId { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
    public DateTimeOffset? NextAttemptAtUtc { get; set; }

    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; set; }

    public DateTimeOffset? FirstAttemptAtUtc { get; set; }

    public DateTimeOffset? ReviewRequiredAtUtc { get; set; }
    public string? ReviewReason { get; set; }

    public string? RecipientEmail { get; set; }

    public string? TraceParent { get; set; }

    public string? TraceState { get; set; }
}