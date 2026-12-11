using Ecommerce.Contracts.Orders;
using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Data;
using Notifications.Worker.Services;
using Testcontainers.PostgreSql;
using Xunit;


namespace Notifications.Worker.IntegrationTests;

public sealed class OrderCancelledHandlerTests : IAsyncLifetime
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
    public async Task HandleAsync_SameEventTwice_CreatesExactlyOneDeliveryJob()
    {
        // Arrange: apply migrations on a fresh context
        await using var setupContext = CreateDbContext();

        await setupContext.Database.MigrateAsync();

        var handler = new OrderCancelledHandler(setupContext);

        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var occurredAtUtc = DateTimeOffset.UtcNow;

        var cancellationEvent = new OrderCancelled(
            EventId: eventId,
            OrderId: orderId,
            CustomerId: customerId,
            CancelledAtUtc: occurredAtUtc);

        // Act: handle the exact same cancellation event twice
        await handler.HandleAsync(cancellationEvent, CancellationToken.None);
        await handler.HandleAsync(cancellationEvent, CancellationToken.None);

        // Assert: inspect state using a fresh DbContext
        await using var verifyContext = CreateDbContext();
        var deliveries = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .ToListAsync();

        var delivery = Assert.Single(deliveries);
        Assert.Equal(eventId, delivery.EventId);
        Assert.Equal(orderId, delivery.OrderId);
        Assert.Equal(customerId, delivery.CustomerId);
        Assert.Null(delivery.SentAtUtc);
    }

    [Fact]
    public async Task HandleAsync_ConcurrentDuplicateEvents_CreatesExactlyOneDeliveryJob()
    {
        // Arrange: apply migrations and construct two independent context/handler pairs
        await using var setupContext = CreateDbContext();
        await setupContext.Database.MigrateAsync();

        await using var firstContext = CreateDbContext();
        await using var secondContext = CreateDbContext();

        var firstHandler = new OrderCancelledHandler(firstContext);
        var secondHandler = new OrderCancelledHandler(secondContext);

        var eventId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var occurredAtUtc = DateTimeOffset.UtcNow;

        var cancellationEvent = new OrderCancelled(
            EventId: eventId,
            OrderId: orderId,
            CustomerId: customerId,
            CancelledAtUtc: occurredAtUtc);

        // Act: start both calls before awaiting completion together
        var firstTask = firstHandler.HandleAsync(cancellationEvent, CancellationToken.None);
        var secondTask = secondHandler.HandleAsync(cancellationEvent, CancellationToken.None);

        await Task.WhenAll(firstTask, secondTask);

        // Assert: verify persisted state using a third fresh context
        await using var verifyContext = CreateDbContext();
        var deliveries = await verifyContext.NotificationDeliveries
            .AsNoTracking()
            .ToListAsync();

        var delivery = Assert.Single(deliveries);
        Assert.Equal(eventId, delivery.EventId);
        Assert.Equal(orderId, delivery.OrderId);
        Assert.Equal(customerId, delivery.CustomerId);
        Assert.Null(delivery.SentAtUtc);

    }
    private NotificationsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(_postgresContainer.GetConnectionString())
            .Options;

        return new NotificationsDbContext(options);
    }
}