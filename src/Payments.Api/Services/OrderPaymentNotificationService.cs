using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
using Payments.Api.Data;
using System.Net;

namespace Payments.Api.Services;

public sealed class OrderPaymentNotificationService(
    PaymentsDbContext db,
    IHttpClientFactory httpClientFactory)
{
    public async Task NotifyAsync(
        PaymentAttempt attempt,
        CancellationToken cancellationToken)
    {
        // Only succeeded attempts need order verification; skip if already marked notified.
        if (attempt.Status != PaymentAttemptStatus.Succeeded ||
            attempt.OrderNotifiedAtUtc is not null)
        {
            return;
        }

        using var client = httpClientFactory.CreateClient("Orders");
       // Create the pre - configured "Orders" client and trigger the idempotent verify endpoint.
        using var response = await client.PostAsync(
            $"orders/{attempt.OrderId}/payments/{attempt.Id}/verify",
            content: null,
            cancellationToken: cancellationToken);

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