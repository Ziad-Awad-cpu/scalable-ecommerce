using Notifications.Worker.Data;

namespace Notifications.Worker.Services;

public interface IEmailSender
{
    Task<string> SendOrderCancelledAsync (NotificationDelivery delivery,
        CancellationToken cancellationToken);
}