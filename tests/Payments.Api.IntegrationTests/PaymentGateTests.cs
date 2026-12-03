using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Payments.Api.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Text.Json;
using Testcontainers.PostgreSql;
using Xunit;


namespace Payments.Api.IntegrationTests;

public sealed class PaymentGateTests
{
    [Fact]
    public async Task CloseGate_WithNoPendingOrSucceededAttempts_ClosesAndIsIdempotent()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory = new PaymentsApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();

        await using(var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

            await db.Database.MigrateAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateServiceToken());

        var url = $"/internal/orders/{orderId}/payment-gate/close";

        // First close attempt -> 200 OK
        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, url);
        using var firstResponse = await client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        // Verify persisted state in a fresh scope after first close
        await using (var verifyScope1 = factory.Services.CreateAsyncScope())
        {
            var verifyDb1 = verifyScope1.ServiceProvider
                .GetRequiredService<PaymentsDbContext>();

            var gates = await verifyDb1.OrderPaymentGates
                .Where(g => g.OrderId == orderId)
                .ToListAsync();

            Assert.Single(gates);
            Assert.True(gates[0].IsClosed);

            var attemptCount = await verifyDb1.PaymentAttempts
                .CountAsync(a => a.OrderId == orderId);
            Assert.Equal(0, attemptCount);
        }

        // Repeated close attempt -> 200 OK (idempotent)
        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, url);
        using var secondResponse = await client.SendAsync(secondRequest);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);

        var body = await secondResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(orderId, body.GetProperty("orderId").GetGuid());
        Assert.True(body.GetProperty("isClosed").GetBoolean());

        // Verify persisted state in a fresh scope after repeated close
        await using (var verifyScope2 = factory.Services.CreateAsyncScope())
        {
            var verifyDb2 = verifyScope2.ServiceProvider
                .GetRequiredService<PaymentsDbContext>();

            var gates = await verifyDb2.OrderPaymentGates
                .Where(g => g.OrderId == orderId)
                .ToListAsync();

            Assert.Single(gates);
            Assert.True(gates[0].IsClosed);

            var attemptCount = await verifyDb2.PaymentAttempts
                .CountAsync(a => a.OrderId == orderId);
            Assert.Equal(0, attemptCount);
        }
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Pending)]
    [InlineData(PaymentAttemptStatus.Succeeded)]
    public async Task CloseGate_WithPendingOrSucceededAttempt_ReturnsConflict(
    PaymentAttemptStatus status)
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        await using var factory = new PaymentsApiFactory(database.GetConnectionString());

        var orderId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

            await db.Database.MigrateAsync();

            db.OrderPaymentGates.Add(new OrderPaymentGate
            {
                OrderId = orderId,
                IsClosed = false
            });

            db.PaymentAttempts.Add(new PaymentAttempt
            {
                Id = attemptId,
                OrderId = orderId,
                Status = status,
                Amount = 1100m,
                Currency = "EGP",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });

            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateServiceToken());

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/internal/orders/{orderId}/payment-gate/close");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using (var verifyScope = factory.Services.CreateAsyncScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

            var gate = await verifyDb.OrderPaymentGates
                .SingleOrDefaultAsync(g => g.OrderId == orderId);

            Assert.NotNull(gate);
            Assert.False(gate.IsClosed);

            var attempt = await verifyDb.PaymentAttempts
                .SingleOrDefaultAsync(a => a.Id == attemptId);

            Assert.NotNull(attempt);
            Assert.Equal(orderId, attempt.OrderId);
            Assert.Equal(status, attempt.Status);
        }
    }

    [Fact]
    public async Task CreateAttempt_WithClosedGate_ReturnsConflictWithoutCreatingPayment()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        var orderId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        await using var factory = new PaymentsApiFactory(
        database.GetConnectionString(), orderId, customerId);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

            await db.Database.MigrateAsync();

            db.OrderPaymentGates.Add(new OrderPaymentGate
            {
                OrderId = orderId,
                IsClosed = true
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var response = await client.PostAsJsonAsync(
            "/payments/attempts",
            new { attemptId, orderId });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider
                .GetRequiredService<PaymentsDbContext>();

            // C: Reload the gate and assert IsClosed is true.
            var gate = await db.OrderPaymentGates
                .SingleAsync(g => g.OrderId == orderId);

            Assert.True(gate.IsClosed);

            var hasAttempt = await db.PaymentAttempts
                .AnyAsync(a => a.OrderId == orderId);
            Assert.False(hasAttempt);

            var hasCharge = await db.SimulatedCharges
                .AnyAsync(c => c.AttemptId == attemptId);
            Assert.False(hasCharge);
        }
    }
    [Fact]
    public async Task CreatePayment_RacingGateClosure_AllowsOnlyOneToSucceed()
    {
        await using var database = new PostgreSqlBuilder("postgres:17").Build();

        await database.StartAsync();

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();

        await using var factory = new PaymentsApiFactory(database.GetConnectionString(), orderId, customerId);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

            await db.Database.MigrateAsync();

            db.OrderPaymentGates.Add(new OrderPaymentGate
            {
                OrderId = orderId,
                IsClosed = false
            });
            await db.SaveChangesAsync();
        }

        using var paymentClient = factory.CreateClient();
        paymentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateCustomerToken(customerId));

        using var closeClient = factory.CreateClient();
        closeClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateServiceToken());

        var closeUrl = $"/internal/orders/{orderId}/payment-gate/close";

        // Start both requests before awaiting either so they race against the gate row lock
        var paymentTask = paymentClient.PostAsJsonAsync(
            "/payments/attempts",
            new { attemptId, orderId });

        var closeTask = closeClient.PostAsync(closeUrl, content: null);

        await Task.WhenAll(paymentTask, closeTask);

        using var paymentResponse = await paymentTask;
        using var closeResponse = await closeTask;

        var paymentSucceeded = paymentResponse.StatusCode == HttpStatusCode.OK;
        var closeSucceeded = closeResponse.StatusCode == HttpStatusCode.OK;

        // Both returning 200 (or neither returning 200/409) is invalid
        Assert.NotEqual(paymentSucceeded, closeSucceeded);
        Assert.True(
            paymentResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
            $"Unexpected payment status: {paymentResponse.StatusCode}");
        Assert.True(
            closeResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
            $"Unexpected close status: {closeResponse.StatusCode}");

        await using var verifyScope = factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

        var gate = await verifyDb.OrderPaymentGates
            .SingleAsync(g => g.OrderId == orderId);

        var attempts = await verifyDb.PaymentAttempts
            .Where(a => a.OrderId == orderId)
            .ToListAsync();

        var charges = await verifyDb.SimulatedCharges
            .Where(c => c.AttemptId == attemptId)
            .ToListAsync();

        if (paymentSucceeded)
        {
            Assert.False(gate.IsClosed);

            var attempt = Assert.Single(attempts);
            Assert.Equal(attemptId, attempt.Id);
            Assert.Equal(PaymentAttemptStatus.Succeeded, attempt.Status);

            var charge = Assert.Single(charges);
            Assert.Equal(PaymentAttemptStatus.Succeeded, charge.Status);
        }
        else
        {
            Assert.True(gate.IsClosed);
            Assert.Empty(attempts);
            Assert.Empty(charges);
        }
    }

    private static string CreateServiceToken()
    {
        var now = DateTime.UtcNow;


        Claim[] claims =
        [
            new Claim("sub", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"),
            new Claim("azp", "orders-service"),
            new Claim("payment_gate_permission", "payments.close-gate")
        ];

        var token = new JwtSecurityToken(
            issuer: PaymentsApiFactory.TestIssuer,
            audience: PaymentsApiFactory.TestAudience,
            claims: claims,
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                PaymentsApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
    private static string CreateCustomerToken(Guid customerId)
    {
        var now = DateTime.UtcNow;

        Claim[] claims =
        [
            new Claim("sub", customerId.ToString())
        ];

        var token = new JwtSecurityToken(
            issuer: PaymentsApiFactory.TestIssuer,
            audience: PaymentsApiFactory.TestAudience,
            claims: claims,
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                PaymentsApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
