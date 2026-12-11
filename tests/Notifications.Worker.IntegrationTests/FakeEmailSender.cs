using Notifications.Worker.Data;
using Notifications.Worker.Services;

namespace Notifications.Worker.IntegrationTests;

public sealed class FakeEmailSender : IEmailSender
{
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public Func<NotificationDelivery, CancellationToken, Task<string>>? OnSend { get; set; }

    public Task<string> SendOrderCancelledAsync(NotificationDelivery delivery,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _callCount);

        if (OnSend is null)
        {
            throw new InvalidOperationException(
                $"Unexpected call to {nameof(SendOrderCancelledAsync)} for delivery {delivery.Id} with no {nameof(OnSend)} handler configured.");
        }

        return OnSend(delivery, cancellationToken);
    }
}