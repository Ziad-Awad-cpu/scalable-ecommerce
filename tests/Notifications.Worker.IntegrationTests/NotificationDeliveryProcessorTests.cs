using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Data;
using Notifications.Worker.Services;
using Testcontainers.PostgreSql;

namespace Notifications.Worker.IntegrationTests;

public sealed class NotificationDeliveryProcessorTests : IAsyncLifetime
{
    private const string ResolvedRecipientEmail = "customer@example.com";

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

    private NotificationsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(_postgresContainer.GetConnectionString())
            .Options;

        return new NotificationsDbContext(options);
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
        var emailResolver = new FakeCustomerEmailResolver();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(
            processorContext, emailSender, emailResolver);

        // Act
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify through a fresh context
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(0, emailResolver.CallCount);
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
            RecipientEmail = null,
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

        var emailResolver = new FakeCustomerEmailResolver
        {
            OnResolve = (requestedCustomerId, _) =>
            {
                Assert.Equal(customerId, requestedCustomerId);
                return Task.FromResult(ResolvedRecipientEmail);
            }
        };

        // Configure FakeEmailSender so we can inspect the database *mid-flight*
        // while the external send is happening (after lease claim and recipient persistence)
        var emailSender = new FakeEmailSender
        {
            OnSend = async (sentDelivery, _) =>
            {
                Assert.Equal(ResolvedRecipientEmail, sentDelivery.RecipientEmail);

                await using var midFlightContext = CreateDbContext();
                var claimedRow = await midFlightContext.NotificationDeliveries
                    .AsNoTracking()
                    .SingleAsync(x => x.Id == deliveryId);

                Assert.NotNull(claimedRow.LeaseId);
                Assert.NotNull(claimedRow.LeaseExpiresAtUtc);
                Assert.NotNull(claimedRow.FirstAttemptAtUtc);
                Assert.Equal(1, claimedRow.AttemptCount);
                Assert.Equal(ResolvedRecipientEmail, claimedRow.RecipientEmail);

                return expectedProviderEmailId;
            }
        };

        await using var firstProcessorContext = CreateDbContext();
        var firstProcessor = new NotificationDeliveryProcessor(
            firstProcessorContext, emailSender, emailResolver);

        // Act 1: run the first send
        await firstProcessor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert 1: sender and resolver each ran once and the row is marked sent with lease cleared
        await using var afterFirstSendContext = CreateDbContext();
        var afterFirstSend = await afterFirstSendContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, emailResolver.CallCount);
        Assert.Equal(ResolvedRecipientEmail, afterFirstSend.RecipientEmail);
        Assert.NotNull(afterFirstSend.SentAtUtc);
        Assert.Equal(expectedProviderEmailId, afterFirstSend.ProviderEmailId);
        Assert.Equal(1, afterFirstSend.AttemptCount);
        Assert.Null(afterFirstSend.LeaseId);
        Assert.Null(afterFirstSend.LeaseExpiresAtUtc);
        Assert.Null(afterFirstSend.LastError);
        Assert.Null(afterFirstSend.NextAttemptAtUtc);

        // Act 2: call ProcessAsync a second time using a fresh DbContext and processor instance
        await using var secondProcessorContext = CreateDbContext();
        var secondProcessor = new NotificationDeliveryProcessor(
            secondProcessorContext, emailSender, emailResolver);

        await secondProcessor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert 2: already-sent delivery is skipped—no second send, no extra resolve, AttemptCount stays 1
        await using var finalVerifyContext = CreateDbContext();
        var finalRow = await finalVerifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, emailResolver.CallCount);
        Assert.Equal(ResolvedRecipientEmail, finalRow.RecipientEmail);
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
            RecipientEmail = null,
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

        var emailResolver = new FakeCustomerEmailResolver
        {
            OnResolve = (requestedCustomerId, _) =>
            {
                Assert.Equal(customerId, requestedCustomerId);
                return Task.FromResult(ResolvedRecipientEmail);
            }
        };

        var emailSender = new FakeEmailSender
        {
            OnSend = (_, _) => Task.FromException<string>(new HttpRequestException(simulatedErrorMessage))
        };

        await using var firstProcessorContext = CreateDbContext();
        var firstProcessor = new NotificationDeliveryProcessor(
            firstProcessorContext, emailSender, emailResolver);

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
        Assert.Equal(1, emailResolver.CallCount);
        Assert.Equal(ResolvedRecipientEmail, failedRow.RecipientEmail);
        Assert.Equal(1, failedRow.AttemptCount);
        Assert.Null(failedRow.SentAtUtc);
        Assert.Null(failedRow.ProviderEmailId);
        Assert.NotNull(failedRow.FirstAttemptAtUtc);
        Assert.Null(failedRow.LeaseId);
        Assert.NotNull(failedRow.LastError);
        Assert.Contains(simulatedErrorMessage, failedRow.LastError);

        Assert.NotNull(failedRow.NextAttemptAtUtc);
        Assert.InRange(
            failedRow.NextAttemptAtUtc.Value,
            beforeFailureUtc.AddMinutes(1),
            afterFailureUtc.AddMinutes(1));

        // Act 2: immediately call ProcessAsync again through a fresh context/processor
        await using var retryAttemptContext = CreateDbContext();
        var retryProcessor = new NotificationDeliveryProcessor(
            retryAttemptContext, emailSender, emailResolver);

        await retryProcessor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert 2: NextAttemptAtUtc is still in the future, so the claim skips it (no extra call or attempt)
        await using var verifyAfterImmediateRetryContext = CreateDbContext();
        var afterImmediateRetry = await verifyAfterImmediateRetryContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, emailResolver.CallCount);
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

        var emailSender = new FakeEmailSender();
        var emailResolver = new FakeCustomerEmailResolver();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(
            processorContext, emailSender, emailResolver);

        // Act: attempt to process the delivery while another worker's lease is still active
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify through a fresh context that the active lease and delivery state were untouched
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(0, emailResolver.CallCount);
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
            RecipientEmail = null,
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

        var emailResolver = new FakeCustomerEmailResolver
        {
            OnResolve = (requestedCustomerId, _) =>
            {
                Assert.Equal(customerId, requestedCustomerId);
                return Task.FromResult(ResolvedRecipientEmail);
            }
        };

        var emailSender = new FakeEmailSender
        {
            OnSend = async (sentDelivery, _) =>
            {
                Assert.Equal(ResolvedRecipientEmail, sentDelivery.RecipientEmail);

                await using var midFlightContext = CreateDbContext();
                var claimedRow = await midFlightContext.NotificationDeliveries
                    .AsNoTracking()
                    .SingleAsync(x => x.Id == deliveryId);

                Assert.NotNull(claimedRow.LeaseId);
                Assert.NotEqual(oldLeaseId, claimedRow.LeaseId);
                Assert.NotNull(claimedRow.LeaseExpiresAtUtc);
                Assert.True(claimedRow.LeaseExpiresAtUtc.Value > DateTimeOffset.UtcNow);
                Assert.Equal(2, claimedRow.AttemptCount);
                Assert.Equal(firstAttemptAtUtc, claimedRow.FirstAttemptAtUtc);
                Assert.Equal(ResolvedRecipientEmail, claimedRow.RecipientEmail);

                return expectedProviderEmailId;
            }
        };

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(
            processorContext, emailSender, emailResolver);

        // Act
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert
        await using var verifyContext = CreateDbContext();
        var finalRow = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(1, emailResolver.CallCount);
        Assert.Equal(ResolvedRecipientEmail, finalRow.RecipientEmail);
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
        var firstAttemptAtUtc = utcNowWholeSeconds.AddHours(-23).AddMinutes(-30);
        var createdAtUtc = firstAttemptAtUtc.AddMinutes(-5);
        var occurredAtUtc = firstAttemptAtUtc.AddMinutes(-10);
        const string previousError = "Previous attempt failed with 500 Internal Server Error";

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

        var emailSender = new FakeEmailSender();
        var emailResolver = new FakeCustomerEmailResolver();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(
            processorContext, emailSender, emailResolver);

        // Act
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify zero sends and no state mutations through a fresh context
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(0, emailResolver.CallCount);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Equal(firstAttemptAtUtc, saved.FirstAttemptAtUtc);
        Assert.Equal(previousError, saved.LastError);
        Assert.Null(saved.SentAtUtc);
        Assert.Null(saved.LeaseId);
        Assert.Null(saved.LeaseExpiresAtUtc);
        Assert.Null(saved.ProviderEmailId);
        Assert.Null(saved.NextAttemptAtUtc);
    }

    [Fact]
    public async Task ProcessAsync_WhenReviewRequired_DoesNotSendOrChangeDelivery()
    {
        // Arrange: apply migrations and seed an unsent delivery with whole-second UTC timestamps
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var utcNowWholeSeconds = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var firstAttemptAtUtc = utcNowWholeSeconds.AddMinutes(-10);
        var reviewRequiredAtUtc = utcNowWholeSeconds.AddMinutes(-2);
        var createdAtUtc = firstAttemptAtUtc.AddMinutes(-5);
        var occurredAtUtc = firstAttemptAtUtc.AddMinutes(-10);
        const string reviewReason = "ManualReview";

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
            LeaseId = null,
            LeaseExpiresAtUtc = null,
            ReviewRequiredAtUtc = reviewRequiredAtUtc,
            ReviewReason = reviewReason
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        var emailSender = new FakeEmailSender();
        var emailResolver = new FakeCustomerEmailResolver();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(
            processorContext, emailSender, emailResolver);

        // Act
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify through a fresh context that no send occurred and review/attempt fields are untouched
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailSender.CallCount);
        Assert.Equal(0, emailResolver.CallCount);
        Assert.Equal(reviewRequiredAtUtc, saved.ReviewRequiredAtUtc);
        Assert.Equal(reviewReason, saved.ReviewReason);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Equal(firstAttemptAtUtc, saved.FirstAttemptAtUtc);
        Assert.Null(saved.SentAtUtc);
        Assert.Null(saved.ProviderEmailId);
        Assert.Null(saved.LeaseId);
        Assert.Null(saved.LeaseExpiresAtUtc);
    }

    [Fact]
    public async Task MarkExpiredAsync_FlagsOnlyWithoutActiveLeaseExpiredUnsentDeliveries_AndIsIdempotentOnRepeat()
    {
        // Arrange: apply migrations and anchor all timestamps to a fixed whole-second UTC "now"
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var twentyFourHoursAgo = now.AddHours(-24);
        var oneHourAgo = now.AddHours(-1);
        var expiredLeaseAtUtc = now.AddMinutes(-5);
        var activeLeaseAtUtc = now.AddMinutes(10);

        var deliveryAId = Guid.NewGuid();
        var deliveryBId = Guid.NewGuid();
        var deliveryCId = Guid.NewGuid();
        var deliveryDId = Guid.NewGuid();

        var leaseA = Guid.NewGuid();
        var leaseB = Guid.NewGuid();

        const string errorA = "SMTP timeout on previous retry";
        const string errorB = "Temporary gateway 503";
        const string sentProviderId = "msg_already_sent_001";

        var deliveryA = new NotificationDelivery
        {
            Id = deliveryAId,
            EventId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            CreatedAtUtc = twentyFourHoursAgo.AddMinutes(-5),
            OccurredAtUtc = twentyFourHoursAgo.AddMinutes(-10),
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 3,
            FirstAttemptAtUtc = twentyFourHoursAgo,
            NextAttemptAtUtc = now.AddMinutes(-2),
            LastError = errorA,
            LeaseId = leaseA,
            LeaseExpiresAtUtc = expiredLeaseAtUtc,
            ReviewRequiredAtUtc = null,
            ReviewReason = null
        };

        var deliveryB = new NotificationDelivery
        {
            Id = deliveryBId,
            EventId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            CreatedAtUtc = twentyFourHoursAgo.AddMinutes(-5),
            OccurredAtUtc = twentyFourHoursAgo.AddMinutes(-10),
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 2,
            FirstAttemptAtUtc = twentyFourHoursAgo,
            NextAttemptAtUtc = null,
            LastError = errorB,
            LeaseId = leaseB,
            LeaseExpiresAtUtc = activeLeaseAtUtc,
            ReviewRequiredAtUtc = null,
            ReviewReason = null
        };

        var deliveryC = new NotificationDelivery
        {
            Id = deliveryCId,
            EventId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            CreatedAtUtc = oneHourAgo.AddMinutes(-5),
            OccurredAtUtc = oneHourAgo.AddMinutes(-10),
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 1,
            FirstAttemptAtUtc = oneHourAgo,
            NextAttemptAtUtc = null,
            LastError = null,
            LeaseId = null,
            LeaseExpiresAtUtc = null,
            ReviewRequiredAtUtc = null,
            ReviewReason = null
        };

        var deliveryD = new NotificationDelivery
        {
            Id = deliveryDId,
            EventId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            CreatedAtUtc = twentyFourHoursAgo.AddMinutes(-5),
            OccurredAtUtc = twentyFourHoursAgo.AddMinutes(-10),
            SentAtUtc = twentyFourHoursAgo.AddMinutes(1),
            ProviderEmailId = sentProviderId,
            AttemptCount = 1,
            FirstAttemptAtUtc = twentyFourHoursAgo,
            NextAttemptAtUtc = null,
            LastError = null,
            LeaseId = null,
            LeaseExpiresAtUtc = null,
            ReviewRequiredAtUtc = null,
            ReviewReason = null
        };

        setupContext.NotificationDeliveries.AddRange(deliveryA, deliveryB, deliveryC, deliveryD);
        await setupContext.SaveChangesAsync();

        // Act 1: run first sweep at fixed whole-second "now"
        await using var serviceContext = CreateDbContext();
        var reviewService = new NotificationDeliveryReviewService(serviceContext);

        var firstSweepCount = await reviewService.MarkExpiredAsync(now, CancellationToken.None);

        // Assert 1: only Delivery A should be flagged on the first pass
        Assert.Equal(1, firstSweepCount);

        await using var verifyAfterFirstSweep = CreateDbContext();
        var rowsAfterFirstSweep = await verifyAfterFirstSweep.NotificationDeliveries
            .AsNoTracking()
            .Where(x => x.Id == deliveryAId || x.Id == deliveryBId || x.Id == deliveryCId || x.Id == deliveryDId)
            .ToDictionaryAsync(x => x.Id);

        var savedA = rowsAfterFirstSweep[deliveryAId];
        Assert.Equal(now, savedA.ReviewRequiredAtUtc);
        Assert.Equal("RetryWindowExpired", savedA.ReviewReason);
        Assert.Null(savedA.LeaseId);
        Assert.Null(savedA.LeaseExpiresAtUtc);
        Assert.Equal(twentyFourHoursAgo, savedA.FirstAttemptAtUtc);
        Assert.Equal(3, savedA.AttemptCount);
        Assert.Equal(errorA, savedA.LastError);
        Assert.Equal(deliveryA.NextAttemptAtUtc, savedA.NextAttemptAtUtc);
        Assert.Null(savedA.SentAtUtc);

        var savedB = rowsAfterFirstSweep[deliveryBId];
        Assert.Null(savedB.ReviewRequiredAtUtc);
        Assert.Null(savedB.ReviewReason);
        Assert.Equal(leaseB, savedB.LeaseId);
        Assert.Equal(activeLeaseAtUtc, savedB.LeaseExpiresAtUtc);
        Assert.Equal(2, savedB.AttemptCount);
        Assert.Equal(twentyFourHoursAgo, savedB.FirstAttemptAtUtc);
        Assert.Equal(errorB, savedB.LastError);

        var savedC = rowsAfterFirstSweep[deliveryCId];
        Assert.Null(savedC.ReviewRequiredAtUtc);
        Assert.Null(savedC.ReviewReason);
        Assert.Null(savedC.LeaseId);
        Assert.Null(savedC.LeaseExpiresAtUtc);
        Assert.Equal(1, savedC.AttemptCount);
        Assert.Equal(oneHourAgo, savedC.FirstAttemptAtUtc);

        var savedD = rowsAfterFirstSweep[deliveryDId];
        Assert.Null(savedD.ReviewRequiredAtUtc);
        Assert.Null(savedD.ReviewReason);
        Assert.Equal(twentyFourHoursAgo.AddMinutes(1), savedD.SentAtUtc);
        Assert.Equal(sentProviderId, savedD.ProviderEmailId);
        Assert.Equal(1, savedD.AttemptCount);

        // Act 2: repeat MarkExpiredAsync with the exact same "now"
        var secondSweepCount = await reviewService.MarkExpiredAsync(now, CancellationToken.None);

        // Assert 2: 0 rows updated because Delivery A already has ReviewRequiredAtUtc populated
        Assert.Equal(0, secondSweepCount);

        await using var verifyAfterSecondSweep = CreateDbContext();
        var savedAAfterSecondSweep = await verifyAfterSecondSweep.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryAId);

        Assert.Equal(now, savedAAfterSecondSweep.ReviewRequiredAtUtc);
        Assert.Equal("RetryWindowExpired", savedAAfterSecondSweep.ReviewReason);
        Assert.Equal(3, savedAAfterSecondSweep.AttemptCount);
        Assert.Equal(errorA, savedAAfterSecondSweep.LastError);
    }

    [Fact]
    public async Task ProcessAsync_WithSavedRecipient_SendsWithoutResolvingAgain()
    {
        // Arrange: apply migrations and seed an eligible retry delivery with RecipientEmail already saved
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var utcNowWholeSeconds = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var firstAttemptAtUtc = utcNowWholeSeconds.AddMinutes(-10);
        var createdAtUtc = firstAttemptAtUtc.AddMinutes(-5);
        var occurredAtUtc = firstAttemptAtUtc.AddMinutes(-10);

        const string savedRecipientEmail = "original@example.com";
        const string expectedProviderEmailId = "re_retry_saved_recipient_789";

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            RecipientEmail = savedRecipientEmail,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 1,
            FirstAttemptAtUtc = firstAttemptAtUtc,
            NextAttemptAtUtc = null,
            LastError = "Previous transient SMTP timeout",
            LeaseId = null,
            LeaseExpiresAtUtc = null
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        // Leave FakeCustomerEmailResolver unconfigured: any resolution call throws immediately
        var emailResolver = new FakeCustomerEmailResolver();

        var emailSender = new FakeEmailSender
        {
            OnSend = (sentDelivery, _) =>
            {
                Assert.Equal(savedRecipientEmail, sentDelivery.RecipientEmail);
                return Task.FromResult(expectedProviderEmailId);
            }
        };

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(processorContext, emailSender, emailResolver);

        //Act
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify through a fresh context
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(0, emailResolver.CallCount);
        Assert.Equal(1, emailSender.CallCount);
        Assert.Equal(savedRecipientEmail, saved.RecipientEmail);
        Assert.NotNull(saved.SentAtUtc);
        Assert.Equal(expectedProviderEmailId, saved.ProviderEmailId);
        Assert.Equal(2, saved.AttemptCount);
        Assert.Null(saved.LeaseId);
        Assert.Null(saved.LeaseExpiresAtUtc);
        Assert.Null(saved.LastError);
        Assert.Null(saved.NextAttemptAtUtc);
        Assert.Equal(firstAttemptAtUtc, saved.FirstAttemptAtUtc);
    }

    [Theory]
    [InlineData(CustomerEmailUnavailableReason.CustomerNotFound)]
    [InlineData(CustomerEmailUnavailableReason.CustomerDisabled)]
    [InlineData(CustomerEmailUnavailableReason.EmailNotVerified)]
    [InlineData(CustomerEmailUnavailableReason.InvalidCustomerEmail)]
    public async Task ProcessAsync_WhenCustomerEmailUnavailable_FlagsForReviewWithoutSending(
        CustomerEmailUnavailableReason reason)
    {
        // Arrange: apply migrations and seed a fresh, eligible delivery with no recipient email
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        var deliveryId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var utcNowWholeSeconds = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var createdAtUtc = utcNowWholeSeconds.AddMinutes(-5);
        var occurredAtUtc = utcNowWholeSeconds.AddMinutes(-10);
        const string expectedError = "Email unavailable.";

        var delivery = new NotificationDelivery
        {
            Id = deliveryId,
            EventId = eventId,
            OrderId = orderId,
            CustomerId = customerId,
            RecipientEmail = null,
            CreatedAtUtc = createdAtUtc,
            OccurredAtUtc = occurredAtUtc,
            SentAtUtc = null,
            ProviderEmailId = null,
            AttemptCount = 0,
            FirstAttemptAtUtc = null,
            NextAttemptAtUtc = null,
            LastError = null,
            LeaseId = null,
            LeaseExpiresAtUtc = null,
            ReviewRequiredAtUtc = null,
            ReviewReason = null
        };

        setupContext.NotificationDeliveries.Add(delivery);
        await setupContext.SaveChangesAsync();

        var emailResolver = new FakeCustomerEmailResolver
        {
            OnResolve = (requestedCustomerId, _) =>
            {
                Assert.Equal(customerId, requestedCustomerId);
                return Task.FromException<string>(
                    new CustomerEmailUnavailableException(reason, expectedError));
            }
        };

        // Leave FakeEmailSender unconfigured: any send attempt will fail immediately
        var emailSender = new FakeEmailSender();

        await using var processorContext = CreateDbContext();
        var processor = new NotificationDeliveryProcessor(
            processorContext, emailSender, emailResolver);

        // Act: should catch CustomerEmailUnavailableException, flag for review, and return without throwing
        await processor.ProcessAsync(deliveryId, CancellationToken.None);

        // Assert: verify terminal review state through a fresh context
        await using var verifyContext = CreateDbContext();
        var saved = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .SingleAsync(x => x.Id == deliveryId);

        Assert.Equal(1, emailResolver.CallCount);
        Assert.Equal(0, emailSender.CallCount);
        Assert.NotNull(saved.ReviewRequiredAtUtc);
        Assert.Equal(reason.ToString(), saved.ReviewReason);
        Assert.Equal(expectedError, saved.LastError);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Null(saved.RecipientEmail);
        Assert.Null(saved.SentAtUtc);
        Assert.Null(saved.ProviderEmailId);
        Assert.Null(saved.NextAttemptAtUtc);
        Assert.Null(saved.LeaseId);
        Assert.Null(saved.LeaseExpiresAtUtc);
    }
}