using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Data;
using Notifications.Worker.Services;
using Testcontainers.PostgreSql;

namespace Notifications.Worker.IntegrationTests;


public sealed class NotificationDeliveryProcessorTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgresContainer =
    new PostgreSqlBuilder("postgres:17")
        .WithDatabase("notifications_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();
    public async Task InitializeAsync()
    {
        await _postgresContainer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _postgresContainer.DisposeAsync();
    }

    [Fact]
    public async Task ProcessAsync_WhenAlreadySent_DoesNotCallSenderOrChangeDelivery()
    {
        // Arrange: apply migrations and seed an already-sent delivery using whole-second UTC timestamps
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var createdAtUtc = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var occurredAtUtc = new DateTimeOffset(2026, 12, 10, 9, 55, 0, TimeSpan.Zero);
        var sentAtUtc = new DateTimeOffset(2026, 12, 10, 10, 1, 0, TimeSpan.Zero);
        const string providerEmailId = "re_test_email_12345";

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = sentAtUtc,
            ProviderEmailId = providerEmailId,
            AttemptCount = 1,
            LeaseId = null,
            LeaseExpiresAtUtc = null
        };

        setupContext.NotificationDeliveries.Add(delivery);

        await setupContext.SaveChangesAsync();

        var emailSender = new FakeEmailSender();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(processorContext, emailSender);

        // Act
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify through a fresh context
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(sentAtUtc, saved.SentAtUtc);
        Assert.Equal(providerEmailId, saved.ProviderEmailId);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Null(saved.LeaseId);
        Assert.Null(saved.LeaseExpiresAtUtc);
    }

    [Fact]
    public async Task ProcessAsync_WhenSendSucceeds_MarksSentAndDoesNotSendAgain()
    {
        // Arrange: apply migrations and seed an unsent delivery with no lease, retry, or prior attempts
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var createdAtUtc = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);
        var occurredAtUtc = new DateTimeOffset(2026, 12, 10, 13, 55, 0, TimeSpan.Zero);
        const string expectedProviderEmailId = "re_msg_987654321";

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 0,
            FirstAttemptAtUtc = null,
            NextAttemptAtUtc = null,
            LastError = null,
            LeaseId = null,
            LeaseExpiresAtUtc = null
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        // Configure FakeEmailSender so we can inspect the database *mid-flight*
        // while the external send is happening (after the lease claim, before completion)
        var emailSender = new FakeEmailSender
        {
            OnSend = async (_, _) =>
            {
                // Use an independent context so we read committed DB state, not EF change tracker cache
                await using var midFlightContext = CreateDbContext();
                var claimedRow = await midFlightContext.NotificationDeliveries
                .AsNoTracking()
                .SingleAsync(x => x.Id == deliveryId);

                Assert.NotNull(claimedRow.LeaseId);
                Assert.NotNull(claimedRow.LeaseExpiresAtUtc);
                Assert.NotNull(claimedRow.FirstAttemptAtUtc);
                Assert.Equal(1, claimedRow.AttemptCount);

                return expectedProviderEmailId;
            }
        };

        await using var firstProcessorContext = CreateDbContext();
        var firstProcessor = new NotificationDeliveryProcessor(firstProcessorContext,  emailSender);

        // Act 1: run the first send
        await firstProcessor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert 1: sender was called once and the row is now marked sent with lease cleared
        await using var afterFirstSendContext = CreateDbContext();
        var afterFirstSend = await afterFirstSendContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.NotNull(afterFirstSend.SentAtUtc);
        Assert.Equal(expectedProviderEmailId, afterFirstSend.ProviderEmailId);
        Assert.Equal(1, afterFirstSend.AttemptCount);
        Assert.Null(afterFirstSend.LeaseId);
        Assert.Null(afterFirstSend.LeaseExpiresAtUtc);
        Assert.Null(afterFirstSend.LastError);
        Assert.Null(afterFirstSend.NextAttemptAtUtc);

        // Act 2: call ProcessAsync a second time using a fresh DbContext and processor instance
        await using var secondProcessorContext = CreateDbContext();
        var secondProcessor = new NotificationDeliveryProcessor(secondProcessorContext, emailSender);

        await secondProcessor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert 2: already-sent delivery is skipped—no second send and AttemptCount stays 1
        await using var finalVerifyContext = CreateDbContext();
        var finalRow = await finalVerifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, finalRow.AttemptCount);
        Assert.Equal(expectedProviderEmailId, finalRow.ProviderEmailId);
        Assert.Equal(afterFirstSend.SentAtUtc, finalRow.SentAtUtc);
    }

    [Fact]
    public async Task ProcessAsync_WhenSendFails_RecordsErrorSchedulesRetryAndRespectsBackoff()
    {
        // Arrange: apply migrations and seed a clean unsent delivery
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var createdAtUtc = new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);
        var occurredAtUtc = new DateTimeOffset(2026, 12, 10, 14, 55, 0, TimeSpan.Zero);
        const string simulatedErrorMessage = "Simulated Resend API failure (503 Service Unavailable)";

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 0,
            FirstAttemptAtUtc = null,
            NextAttemptAtUtc = null,
            LastError = null,
            LeaseId = null,
            LeaseExpiresAtUtc = null
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        // Configure FakeEmailSender to throw HttpRequestException so ProcessAsync enters failure handling
        var emailSender = new FakeEmailSender
        {
            OnSend = (_,_) => Task.FromException<string>(new HttpRequestException(simulatedErrorMessage))
        };

        await using var firstProcessorContext = CreateDbContext();
        var firstProcessor = new NotificationDeliveryProcessor(firstProcessorContext, emailSender);

        // Capture UTC bounds around the failing run to assert NextAttemptAtUtc without brittle exact-clock equality
        var beforeFailureUtc = DateTimeOffset.UtcNow;

        // Act 1: ProcessAsync should record failure/retry state and rethrow HttpRequestException
        await Assert.ThrowsAsync<HttpRequestException>(() =>
        firstProcessor.ProcessAsync(deliveryId, CancellationToken.None));

        var afterFailureUtc = DateTimeOffset.UtcNow;

        // Assert 1: verify failure state through a fresh context
        await using var afterFailureContext = CreateDbContext();
        var failedRow = await afterFailureContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, failedRow.AttemptCount);
        Assert.Null(failedRow.SentAtUtc);
        Assert.Null(failedRow.ProviderEmailId);
        Assert.NotNull(failedRow.FirstAttemptAtUtc);
        Assert.Null(failedRow.LeaseId);
        Assert.NotNull(failedRow.LastError);
        Assert.Contains(simulatedErrorMessage, failedRow.LastError);

        // NextAttemptAtUtc is set to ~1 minute after the failure happened
        Assert.NotNull(failedRow.NextAttemptAtUtc);
        Assert.InRange(
            failedRow.NextAttemptAtUtc.Value,
            beforeFailureUtc.AddMinutes(1),
            afterFailureUtc.AddMinutes(1));

        // Act 2: immediately call ProcessAsync again through a fresh context/processor
        await using var retryAttemptContext = CreateDbContext();
        var retryProcessor = new NotificationDeliveryProcessor(retryAttemptContext, emailSender);

        await retryProcessor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert 2: NextAttemptAtUtc is still in the future, so the claim skips it (no extra call or attempt)
        await using var verifyAfterImmediateRetryContext = CreateDbContext();
        var afterImmediateRetry = await verifyAfterImmediateRetryContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, afterImmediateRetry.AttemptCount);
        Assert.Equal(failedRow.NextAttemptAtUtc, afterImmediateRetry.NextAttemptAtUtc);
    }


    [Fact]
    public async Task ProcessAsync_WithActiveLease_DoesNotSendOrChangeClaim()
    {
        // Arrange: apply migrations and seed an unsent delivery already claimed by another worker
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var activeLeaseId = Guid.NewGuid();
        var utcNowWholeSeconds = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var leaseExpiresAtUtc = utcNowWholeSeconds.AddMinutes(10);
        var firstAttemptAtUtc = utcNowWholeSeconds;
        var createdAtUtc = utcNowWholeSeconds.AddMinutes(-15);
        var occurredAtUtc = utcNowWholeSeconds.AddMinutes(-20);

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 1,
            FirstAttemptAtUtc = firstAttemptAtUtc,
            NextAttemptAtUtc = null,
            LastError = null,
            LeaseId = activeLeaseId,
            LeaseExpiresAtUtc = leaseExpiresAtUtc
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        // Leave OnSend unset: if ProcessAsync tries to send, FakeEmailSender will throw immediately
        var emailSender = new FakeEmailSender();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(processorContext, emailSender);

        // Act: attempt to process the delivery while another worker's lease is still active
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify through a fresh context that the active lease and delivery state were untouched
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries.AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(activeLeaseId, saved.LeaseId);
        Assert.Equal(leaseExpiresAtUtc, saved.LeaseExpiresAtUtc);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Equal(firstAttemptAtUtc, saved.FirstAttemptAtUtc);
        Assert.Null(saved.SentAtUtc);
    }

    [Fact]
    public async Task ProcessAsync_WithExpiredLease_ReclaimsAndSends()
    {
        // Arrange: seed unsent delivery with whole-second UTC timestamps
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        // Old lease ID, expiry 5 mins ago, FirstAttemptAtUtc 10 mins ago, AttemptCount = 1, no scheduled retry
        var oldLeaseId = Guid.NewGuid();
        var utcNowWholeSeconds = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var expiredLeaseAtUtc = utcNowWholeSeconds.AddMinutes(-5);
        var firstAttemptAtUtc = utcNowWholeSeconds.AddMinutes(-10);
        var createdAtUtc = utcNowWholeSeconds.AddMinutes(-15);
        var occurredAtUtc = utcNowWholeSeconds.AddMinutes(-20);
        const string expectedProviderEmailId = "re_recovered_email_456";

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 1,
            FirstAttemptAtUtc = firstAttemptAtUtc,
            NextAttemptAtUtc = null,
            LastError = "Previous worker crashed mid-flight",
            LeaseId = oldLeaseId,
            LeaseExpiresAtUtc = expiredLeaseAtUtc
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        // Configure fake sender callback & inspect mid-flight state through a separate context
        var emailSender = new FakeEmailSender
        {
            OnSend = async (_, _) =>
            {
                await using var midFlightContext = CreateDbContext();
                var claimedRow = await midFlightContext.NotificationDeliveries
                    .AsNoTracking()
                    .SingleAsync(x => x.Id == deliveryId);

                // Verify new lease ID differs from old ID, expiry is in future, AttemptCount == 2, FirstAttemptAtUtc unchanged
                Assert.NotNull(claimedRow.LeaseId);
                Assert.NotEqual(oldLeaseId, claimedRow.LeaseId);
                Assert.NotNull(claimedRow.LeaseExpiresAtUtc);
                Assert.True(claimedRow.LeaseExpiresAtUtc.Value > DateTimeOffset.UtcNow);
                Assert.Equal(2, claimedRow.AttemptCount);
                Assert.Equal(firstAttemptAtUtc, claimedRow.FirstAttemptAtUtc);

                // Return fixed provider email ID
                return expectedProviderEmailId;
            }
        };

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(processorContext, emailSender);

        // Run ProcessAsync to reclaim expired lease and send
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Verify 1 sender call, populated SentAtUtc, expected provider ID, AttemptCount == 2, cleared lease fields
        await using var verifyContext = CreateDbContext();
        var finalRow = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.NotNull(finalRow.SentAtUtc);
        Assert.Equal(expectedProviderEmailId, finalRow.ProviderEmailId);
        Assert.Equal(2, finalRow.AttemptCount);
        Assert.Null(finalRow.LeaseId);
        Assert.Null(finalRow.LeaseExpiresAtUtc);
        Assert.Null(finalRow.LastError);
        Assert.Null(finalRow.NextAttemptAtUtc);
        Assert.Equal(firstAttemptAtUtc, finalRow.FirstAttemptAtUtc);

    }

    [Fact]
    public async Task ProcessAsync_WhenFirstAttemptExceedsRetryWindow_DoesNotSendOrChangeDelivery()
    {
        // Arrange: apply migrations and seed an unsent delivery with whole-second UTC timestamps
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var utcNowWholeSeconds = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // 23.5 hours ago: older than the 23-hour cutoff, yet safely inside a 24-hour window
        var firstAttemptAtUtc = utcNowWholeSeconds.AddHours(-23).AddMinutes(-30);
        var createdAtUtc = firstAttemptAtUtc.AddMinutes(-5);
        var occurredAtUtc = firstAttemptAtUtc.AddMinutes(-10);
        const string previousError = "Previous attempt failed with 500 Internal Server Error";

        // Lease fields and NextAttemptAtUtc stay null so only the retry-window rule blocks processing
        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 1,
            FirstAttemptAtUtc = firstAttemptAtUtc,
            NextAttemptAtUtc = null,
            LastError = previousError,
            LeaseId = null,
            LeaseExpiresAtUtc = null
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        // Arrange: leave OnSend unset so any attempt to send fails immediately
        var emailSender = new FakeEmailSender();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(processorContext, emailSender);

        // Act: call ProcessAsync on the expired-window delivery
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify zero sends and no state mutations through a fresh context
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Equal(firstAttemptAtUtc, saved.FirstAttemptAtUtc);
        Assert.Equal(previousError, saved.LastError);
        Assert.Null(saved.SentAtUtc);
        Assert.Null(saved.LeaseId);
        Assert.Null(saved.LeaseExpiresAtUtc);
        Assert.Null(saved.ProviderEmailId);
        Assert.Null(saved.NextAttemptAtUtc);
    }
    private NotificationsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(_postgresContainer.GetConnectionString())
            .Options;

        return new NotificationsDbContext(options);
    }
}