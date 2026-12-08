using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Notifications.Worker.Data;

namespace Notifications.Worker.Services;

public sealed class ResendEmailSender(
    HttpClient httpClient,
    IConfiguration configuration,
    IHostEnvironment environment) : IEmailSender
{
    private const string ResendEmailsEndpoint = "https://api.resend.com/emails";

    public async Task<string> SendOrderCancelledAsync(
        NotificationDelivery delivery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        if(delivery.Id == Guid.Empty)
        {
            throw new ArgumentException("NotificationDelivery.Id must not be empty.", nameof(delivery));
        }

        if(delivery.OrderId == Guid.Empty)
        {
            throw new ArgumentException("NotificationDelivery.OrderId must not be empty.", nameof(delivery));
        }

        if(delivery.OccurredAtUtc == default)
        {
            throw new ArgumentException("NotificationDelivery.OccurredAtUtc must be set.", nameof(delivery));
        }

        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Customer email resolution is not implemented outside Development environments.");
        }

        var apiKey = configuration["Resend:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Configuration value 'Resend:ApiKey' is missing or empty.");
        }

        var fromAddress = configuration["Email:From"];
        if (string.IsNullOrWhiteSpace(fromAddress))
        {
            throw new InvalidOperationException("Configuration value 'Email:From' is missing or empty.");
        }

        var recipientOverride = configuration["Email:DevelopmentRecipientOverride"];
        if (string.IsNullOrWhiteSpace(recipientOverride))
        {
            throw new InvalidOperationException(
                "Configuration value 'Email:DevelopmentRecipientOverride' is missing or empty.");
        }

        var payload = new ResendSendEmailRequest(
            From: fromAddress,
            To: [recipientOverride],
            Subject: $"Order {delivery.OrderId} Cancelled",
            Text: $"Order {delivery.OrderId} was cancelled at {delivery.OccurredAtUtc:O}.\n\n" +
                  "Best regards,\n" +
                  "Ziad Ahmed");

        using var request = new HttpRequestMessage(HttpMethod.Post, ResendEmailsEndpoint)
        {
            Content = JsonContent.Create(payload)
        };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", $"order-cancelled/{delivery.Id}");

        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var resendResponse = await response.Content
            .ReadFromJsonAsync<ResendSendEmailResponse>(cancellationToken);

        if (resendResponse is null || string.IsNullOrWhiteSpace(resendResponse.Id))
        {
            throw new InvalidOperationException("Resend API response did not include a valid email 'id'.");
        }

        return resendResponse.Id;
    }

    private sealed record ResendSendEmailRequest(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("text")] string Text);

    private sealed record ResendSendEmailResponse(
        [property: JsonPropertyName("id")] string? Id);
}