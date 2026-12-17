namespace Notifications.Worker;

using System.Data.Common;
using System.Text.Json;
using Ecommerce.Contracts.Orders;
using Microsoft.EntityFrameworkCore;
using Notifications.Worker.Services;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System.Diagnostics;
using System.Text;

public class Worker(
    ILogger<Worker> logger,
    IConfiguration configuration,
    IServiceScopeFactory serviceScopeFactory) : BackgroundService
{

    public const string ActivitySourceName = "Notifications.Worker.RabbitMq";

    public static readonly ActivitySource Activities =
    new(ActivitySourceName);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMq:HostName"]
                ?? throw new InvalidOperationException("RabbitMq:HostName is missing."),
            Port = configuration.GetValue<int>("RabbitMq:Port", 5672),
            VirtualHost = configuration["RabbitMq:VirtualHost"] ?? "/",
            UserName = configuration["RabbitMq:Username"]
                ?? throw new InvalidOperationException("RabbitMq:Username is missing."),
            Password = configuration["RabbitMq:Password"]
                ?? throw new InvalidOperationException("RabbitMq:Password is missing."),
            ClientProvidedName = "notifications-worker"
        };

        // Read main topology names from config.
        var exchangeName = configuration["RabbitMq:ExchangeName"]
            ?? throw new InvalidOperationException("RabbitMq:ExchangeName is missing.");
        var queueName = configuration["RabbitMq:NotificationsQueueName"]
            ?? throw new InvalidOperationException("RabbitMq:NotificationsQueueName is missing.");
        var routingKey = configuration["RabbitMq:OrderCancelledRoutingKey"]
            ?? throw new InvalidOperationException("RabbitMq:OrderCancelledRoutingKey is missing.");

        // Read dead-letter topology names from config.
        var deadLetterExchangeName = configuration["RabbitMq:DeadLetterExchangeName"]
            ?? throw new InvalidOperationException("RabbitMq:DeadLetterExchangeName is missing.");
        var deadLetterQueueName = configuration["RabbitMq:DeadLetterQueueName"]
            ?? throw new InvalidOperationException("RabbitMq:DeadLetterQueueName is missing.");
        var deadLetterRoutingKey = configuration["RabbitMq:DeadLetterRoutingKey"]
            ?? throw new InvalidOperationException("RabbitMq:DeadLetterRoutingKey is missing.");

        try
        {
            // A connection is the network connection to RabbitMQ.
            await using var connection =
                await factory.CreateConnectionAsync(stoppingToken);

            // A channel carries messaging operations over it. Both should remain open rather than being recreated for every message.
            await using var channel =
                await connection.CreateChannelAsync(cancellationToken: stoppingToken);

            // Exchange receives published msgs & routes by key; Direct = exact routingKey match.
            // durable: true survives broker restart; autoDelete: false keeps it when unused.
            await channel.ExchangeDeclareAsync(
                exchange: exchangeName,
                type: ExchangeType.Direct,
                durable: true,
                autoDelete: false,
                cancellationToken: stoppingToken);

            // Queue buffers msgs for consumers; exclusive: false allows shared/reconnecting consumers.
            await channel.QueueDeclareAsync(
                queue: queueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: stoppingToken);

            // Bind queue to exchange with routingKey so matching msgs flow into this queue.
            await channel.QueueBindAsync(
                queue: queueName,
                exchange: exchangeName,
                routingKey: routingKey,
                cancellationToken: stoppingToken);

            // Declare dead-letter exchange, queue, and binding before registering consumer.
            await channel.ExchangeDeclareAsync(
                exchange: deadLetterExchangeName,
                type: ExchangeType.Direct,
                durable: true,
                autoDelete: false,
                cancellationToken: stoppingToken);

            await channel.QueueDeclareAsync(
                queue: deadLetterQueueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: stoppingToken);

            await channel.QueueBindAsync(
                queue: deadLetterQueueName,
                exchange: deadLetterExchangeName,
                routingKey: deadLetterRoutingKey,
                cancellationToken: stoppingToken);

            // Limit to 1 unacked msg in flight per consumer so slow/failing work doesn't pile up.
            await channel.BasicQosAsync(
                prefetchSize: 0,
                prefetchCount: 1,
                global: false,
                cancellationToken: stoppingToken);

            // Async consumer that dispatches deliveries to async ReceivedAsync handlers.
            var consumer = new AsyncEventingBasicConsumer(channel);

            consumer.ReceivedAsync += async (_, eventArgs) =>
            {
                string? ReadTraceHeader(string name)
                {
                    var headers = eventArgs.BasicProperties.Headers;

                    if (headers is null || !headers.TryGetValue(name, out var value))
                    {
                        return null;
                    }

                    return value switch
                    {
                        byte[] bytes => Encoding.UTF8.GetString(bytes),
                        string text => text,
                        _ => null
                    };
                }

                ActivityContext.TryParse(
                    ReadTraceHeader("traceparent"),
                    ReadTraceHeader("tracestate"),
                    isRemote: true,
                    context: out var parentContext);

                using var activity = Activities.StartActivity(
                    "order-cancelled.consume",
                    ActivityKind.Consumer,
                    parentContext);

                activity?.SetTag("messaging.destination.name", queueName);

                OrderCancelled? orderCancelled;

                try
                {
                    orderCancelled = JsonSerializer.Deserialize<OrderCancelled>(eventArgs.Body.Span);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(
                        ex,
                        "Malformed OrderCancelled JSON payload on queue {Queue} (DeliveryTag: {DeliveryTag}).",
                        queueName,
                        eventArgs.DeliveryTag);

                    // Reject without requeue so RabbitMQ dead-letters malformed payloads.
                    await channel.BasicNackAsync(
                        deliveryTag: eventArgs.DeliveryTag,
                        multiple: false,
                        requeue: false,
                        cancellationToken: stoppingToken);
                    return;
                }

                if (orderCancelled is null ||
                    orderCancelled.EventId == Guid.Empty ||
                    orderCancelled.OrderId == Guid.Empty ||
                    orderCancelled.CustomerId == Guid.Empty ||
                    orderCancelled.CancelledAtUtc == default)
                {
                    logger.LogWarning(
                        "Received invalid OrderCancelled payload on queue {Queue} (DeliveryTag: {DeliveryTag}).",
                        queueName,
                        eventArgs.DeliveryTag);

                    // Reject without requeue so RabbitMQ dead-letters invalid payloads.
                    await channel.BasicNackAsync(
                        deliveryTag: eventArgs.DeliveryTag,
                        multiple: false,
                        requeue: false,
                        cancellationToken: stoppingToken);
                    return;
                }

                activity?.SetTag(
                    "messaging.message.id",
                    orderCancelled.EventId.ToString());

                logger.LogInformation(
                    "Received OrderCancelled event {EventId} for order {OrderId} (DeliveryTag: {DeliveryTag}).",
                    orderCancelled.EventId,
                    orderCancelled.OrderId,
                    eventArgs.DeliveryTag);

                // Wrap only scope creation, handler resolution, and HandleAsync so transient DB faults requeue cleanly
                // without preventing prefetch 1 from moving on after backoff.
                try
                {
                    await using var scope = serviceScopeFactory.CreateAsyncScope();
                    var handler = scope.ServiceProvider.GetRequiredService<OrderCancelledHandler>();

                    // Persist the NotificationDelivery row durably before acknowledging to RabbitMQ.
                    await handler.HandleAsync(orderCancelled, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Shutdown requested: return without ACK so closing the connection allows broker redelivery.
                    return;
                }
                catch (Exception ex) when (ex is DbException or TimeoutException or OperationCanceledException)
                {
                    logger.LogError(
                        ex,
                        "Database failure persisting OrderCancelled event {EventId} for order {OrderId} (DeliveryTag: {DeliveryTag}). Retrying after 5s.",
                        orderCancelled.EventId,
                        orderCancelled.OrderId,
                        eventArgs.DeliveryTag);
                    try
                    {
                        // Back off briefly before NACK + requeue so a struggling DB isn't hammered immediately.
                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

                        // NACK this single delivery and requeue it for another attempt.
                        await channel.BasicNackAsync(
                            deliveryTag: eventArgs.DeliveryTag,
                            multiple: false,
                            requeue: true,
                            cancellationToken: stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    return;
                }

                // ACK only this single delivery after durable save succeeds.
                await channel.BasicAckAsync(
                    deliveryTag: eventArgs.DeliveryTag,
                    multiple: false,
                    cancellationToken: stoppingToken);
            };

            // Start consuming with autoAck: false so RabbitMQ keeps deliveries unacked until explicit ACK.
            await channel.BasicConsumeAsync(
                queue: queueName,
                autoAck: false,
                consumer: consumer,
                cancellationToken: stoppingToken);

            logger.LogInformation(
                "RabbitMQ topology ready: exchange {Exchange}, queue {Queue}, routing key {RoutingKey}.",
                exchangeName,
                queueName,
                routingKey);

            // Keep BackgroundService alive until host shutdown signals stoppingToken.
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful host shutdown; let connection/channel dispose cleanly.
            logger.LogInformation("Notifications worker stopping.");
        }
    }
}