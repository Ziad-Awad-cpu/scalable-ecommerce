using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
using Payments.Api.Data;
using System.Net;

namespace Payments.Api.Services;

public sealed class OrderPaymentNotificationService(
    PaymentsDbContext db,
    IHttpClientFactory httpClientFactory,
    ServiceTokenProvider serviceTokenProvider)
{
    public async Task NotifyAsync(
        PaymentAttempt attempt,
        CancellationToken cancellationToken
        )
    {
        // Only succeeded attempts need order verification; skip if already marked notified.
        if (attempt.Status != PaymentAttemptStatus.Succeeded ||
            attempt.OrderNotifiedAtUtc is not null)
        {
            return;
        }

        var accessToken = await serviceTokenProvider.GetTokenAsync(cancellationToken);

        using var client = httpClientFactory.CreateClient("Orders");

        using var request = new HttpRequestMessage(
             HttpMethod.Post,
             $"orders/{attempt.OrderId}/payments/{attempt.Id}/verify");

        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(request, cancellationToken);

        // Require a 2xx response before recording notification success so transient failures
        // or conflicts remain eligible for retry by the caller or reconciliation worker.
        response.EnsureSuccessStatusCode();

        // Conditionally set OrderNotifiedAtUtc only while still Succeeded and unnotified,
        // keeping repeated or concurrent notifications safe and idempotent.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "PaymentAttempts"
            SET "OrderNotifiedAtUtc" = {DateTimeOffset.UtcNow}
            WHERE "Id" = {attempt.Id}
              AND "Status" = {(int)PaymentAttemptStatus.Succeeded}
              AND "OrderNotifiedAtUtc" IS NULL
            """, cancellationToken);
    }
}