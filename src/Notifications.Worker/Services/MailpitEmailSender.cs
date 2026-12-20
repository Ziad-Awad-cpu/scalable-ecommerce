using System.Net.Http.Json;
using System.Text.Json;
using Notifications.Worker.Data;

namespace Notifications.Worker.Services;

public sealed class MailpitEmailSender(HttpClient httpClient) : IEmailSender
{
    public async Task<string> SendOrderCancelledAsync(
        NotificationDelivery delivery,
        CancellationToken cancellationToken)
    {
        var recipient = delivery.RecipientEmail;

        if (string.IsNullOrWhiteSpace(recipient))
        {
            throw new InvalidOperationException(
                "Notification delivery must have a saved recipient email before sending.");
        }

        var message = new
        {
            From = new { Email = "notifications@example.test", Name = "Ecommerce Demo" },
            To = new[] { new { Email = recipient } },
            Subject = $"Order {delivery.OrderId} Cancelled",
            Text = $"Order {delivery.OrderId} was cancelled at {delivery.OccurredAtUtc:O}."
        };

        using var response = await httpClient.PostAsJsonAsync(
            "api/v1/send", message, JsonSerializerOptions.Default, cancellationToken);

        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<MailpitSendResponse>(
            cancellationToken);

        if (string.IsNullOrWhiteSpace(result?.Id))
        {
            throw new InvalidOperationException("Mailpit did not return a message ID.");
        }

        return result.Id;
    }

    private sealed record MailpitSendResponse(string Id);
}