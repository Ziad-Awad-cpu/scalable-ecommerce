using Ecommerce.Contracts.Orders;
using RabbitMQ.Client;
using System.Reflection.Metadata.Ecma335;
using System.Text.Json;
using System.Diagnostics;
using System.Text;

namespace Orders.Api.Services;

public sealed class RabbitMqOrderEventPublisher(
    IConfiguration configuration) : IOrderEventPublisher, IAsyncDisposable
{

    // The semaphore prevents simultaneous callers from publishing through the same channel.
    // RabbitMQ connections and channels should generally be reused.
    private readonly SemaphoreSlim gate = new(1, 1);
    private IConnection? connection;
    private IChannel? channel;

    private bool disposed;

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        // Check cancellation first—even before the fast path—so cancelled work fails immediately.
        cancellationToken.ThrowIfCancellationRequested();

        // Fast path: reuse existing open connection and channel without reconnecting.
        if (connection is { IsOpen: true } && channel is { IsOpen: true })
        {
            return;
        }

        // Tear down any stale/half-open channel and connection before creating new ones.
        if (channel is not null)
        {
            try
            {
                await channel.CloseAsync(cancellationToken);
            }
            catch
            {
                // Ignore close faults on dead/broken channels; DisposeAsync still cleans up.
            }

            await channel.DisposeAsync();
            channel = null;
        }

        if (connection is not null)
        {
            try
            {
                await connection.CloseAsync(cancellationToken);
            }
            catch
            {
                // Ignore close faults on dead/broken connections; DisposeAsync still cleans up.
            }

            await connection.DisposeAsync();
            connection = null;
        }

        // Re-check cancellation right before opening replacement resources.
        cancellationToken.ThrowIfCancellationRequested();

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
            ClientProvidedName = "orders-outbox-publisher",
            // Disable automatic background recovery so reconnects happen explicitly on the next publish attempt.
            AutomaticRecoveryEnabled = false
        };

        var exchangeName = configuration["RabbitMq:ExchangeName"]
            ?? throw new InvalidOperationException("RabbitMq:ExchangeName is missing.");
        var queueName = configuration["RabbitMq:NotificationsQueueName"]
            ?? throw new InvalidOperationException("RabbitMq:NotificationsQueueName is missing.");
        var routingKey = configuration["RabbitMq:OrderCancelledRoutingKey"]
            ?? throw new InvalidOperationException("RabbitMq:OrderCancelledRoutingKey is missing.");

        IConnection? newConnection = null;
        IChannel? newChannel = null;

        try
        {
            newConnection = await factory.CreateConnectionAsync(cancellationToken);

            var options = new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true);

            newChannel = await newConnection.CreateChannelAsync(options, cancellationToken);

            // Declare exchange, queue, and binding idempotently so messages aren't dropped if Notifications starts later.
            await newChannel.ExchangeDeclareAsync(
                exchange: exchangeName,
                type: ExchangeType.Direct,
                durable: true,
                autoDelete: false,
                cancellationToken: cancellationToken);

            await newChannel.QueueDeclareAsync(
                queue: queueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: cancellationToken);

            await newChannel.QueueBindAsync(
                queue: queueName,
                exchange: exchangeName,
                routingKey: routingKey,
                cancellationToken: cancellationToken);

            // Store only after connection, channel, and topology setup succeed.
            connection = newConnection;
            channel = newChannel;
        }
        catch
        {
            try
            {
                if (newChannel is not null)
                {
                    await newChannel.DisposeAsync();
                }
            }
            finally
            {
                if (newConnection is not null)
                {
                    await newConnection.DisposeAsync();
                }
            }

            throw;
        }
    }

    public async Task PublishAsync(OrderCancelled message, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
        cancellationToken);

        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var publishToken = timeout.Token;

        var exchangeName = configuration["RabbitMq:ExchangeName"]
            ?? throw new InvalidOperationException("RabbitMq:ExchangeName is missing.");
        var routingKey = configuration["RabbitMq:OrderCancelledRoutingKey"]
            ?? throw new InvalidOperationException("RabbitMq:OrderCancelledRoutingKey is missing.");

        await gate.WaitAsync(publishToken);

        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            await EnsureConnectedAsync(publishToken);

            // EnsureConnectedAsync guarantees an open confirmation-enabled channel when it returns.
            var activeChannel = channel!;

            var body = JsonSerializer.SerializeToUtf8Bytes(message);

            var properties = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = message.EventId.ToString(),
                Type = "orders.order-cancelled.v1"
            };

            var currentActivity = Activity.Current;

            if (currentActivity is { IdFormat: ActivityIdFormat.W3C, Id: not null })
            {
                var headers = new Dictionary<string, object?>
                {
                    ["traceparent"] = Encoding.UTF8.GetBytes(currentActivity.Id)
                };

                if (!string.IsNullOrWhiteSpace(currentActivity.TraceStateString))
                {
                    headers["tracestate"] = Encoding.UTF8.GetBytes(
                        currentActivity.TraceStateString);
                }

                properties.Headers = headers;
            }

            // mandatory: true ensures unroutable messages aren't silently dropped; await awaits publisher ACK.
            await activeChannel.BasicPublishAsync(
                exchange: exchangeName,
                routingKey: routingKey,
                mandatory: true,
                basicProperties: properties,
                body: body,
                cancellationToken: publishToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();

        try
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            try
            {
                if (channel is not null)
                {
                    await channel.DisposeAsync();
                }
            }
            finally
            {
                try
                {
                    if (connection is not null)
                    {
                        await connection.DisposeAsync();
                    }
                }
                finally
                {
                    channel = null;
                    connection = null;
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }
}