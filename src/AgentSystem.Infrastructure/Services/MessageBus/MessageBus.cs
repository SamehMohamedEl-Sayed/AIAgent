using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AgentSystem.Infrastructure.Services.MessageBus;

public sealed class MessageBusOptions
{
    public const string SectionName = "MessageBus";

    /// <summary><c>InMemory</c> or <c>RabbitMQ</c>.</summary>
    public string Provider { get; set; } = "InMemory";

    public string ConnectionString { get; set; } = "amqp://guest:guest@localhost:5672/";

    public string ExchangeName { get; set; } = "agentsystem.events";

    public string QueueName { get; set; } = "agentsystem.default";

    /// <summary>Messages that exhaust their retries are routed here.</summary>
    public string DeadLetterExchange { get; set; } = "agentsystem.events.dlx";

    public int PrefetchCount { get; set; } = 20;

    public int MaxRetries { get; set; } = 5;
}

/// <summary>
/// Process-local bus. The default in development and tests, and a working
/// fallback in single-instance deployments where a broker would be overkill.
/// </summary>
public sealed class InMemoryMessageBus : IMessageBus
{
    private readonly ConcurrentDictionary<string, List<Func<IntegrationEvent, CancellationToken, Task>>> _handlers =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ILogger<InMemoryMessageBus> _logger;

    public InMemoryMessageBus(ILogger<InMemoryMessageBus> logger) => _logger = logger;

    public async Task PublishAsync(IntegrationEvent @event, CancellationToken cancellationToken = default)
    {
        var subscribers = _handlers.GetValueOrDefault(@event.Type);
        var wildcard = _handlers.GetValueOrDefault("*");

        var all = (subscribers ?? []).Concat(wildcard ?? []).ToArray();

        if (all.Length == 0)
        {
            _logger.LogDebug("No subscriber for {EventType}", @event.Type);
            return;
        }

        foreach (var handler in all)
        {
            try
            {
                await handler(@event, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // One bad subscriber must not stop the others.
                _logger.LogError(ex, "Subscriber for {EventType} threw", @event.Type);
            }
        }
    }

    public async Task PublishBatchAsync(IEnumerable<IntegrationEvent> events, CancellationToken cancellationToken = default)
    {
        foreach (var @event in events)
        {
            await PublishAsync(@event, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task SubscribeAsync(string eventType, Func<IntegrationEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        _handlers.AddOrUpdate(
            eventType,
            _ => [handler],
            (_, existing) =>
            {
                lock (existing)
                {
                    existing.Add(handler);
                    return existing;
                }
            });

        return Task.CompletedTask;
    }

    public Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
}

/// <summary>
/// RabbitMQ transport with a topic exchange, per-queue dead-lettering and
/// manual acknowledgement, giving at-least-once delivery.
///
/// The connection is opened lazily so the application still starts when the
/// broker is temporarily unavailable.
/// </summary>
public sealed class RabbitMqMessageBus : IMessageBus, IAsyncDisposable
{
    private readonly MessageBusOptions _options;
    private readonly ILogger<RabbitMqMessageBus> _logger;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;

    public RabbitMqMessageBus(MessageBusOptions options, ILogger<RabbitMqMessageBus> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task PublishAsync(IntegrationEvent @event, CancellationToken cancellationToken = default)
    {
        var channel = await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(@event, JsonDefaults.Options));

        var properties = new BasicProperties
        {
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            MessageId = @event.Id.ToString(),
            CorrelationId = @event.CorrelationId,
            Type = @event.Type,
            Timestamp = new AmqpTimestamp(@event.OccurredOn.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?>
            {
                ["schema-version"] = @event.SchemaVersion,
                ["tenant-id"] = @event.TenantId?.ToString()
            }
        };

        await channel.BasicPublishAsync(
            exchange: _options.ExchangeName,
            routingKey: @event.Type,
            mandatory: false,
            basicProperties: properties,
            body: body,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Published {EventType} ({EventId}) to {Exchange}", @event.Type, @event.Id, _options.ExchangeName);
    }

    public async Task PublishBatchAsync(IEnumerable<IntegrationEvent> events, CancellationToken cancellationToken = default)
    {
        foreach (var @event in events)
        {
            await PublishAsync(@event, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SubscribeAsync(string eventType, Func<IntegrationEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        var channel = await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);

        var queueName = $"{_options.QueueName}.{eventType}";

        await channel.QueueDeclareAsync(
            queue: queueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = _options.DeadLetterExchange
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await channel.QueueBindAsync(queueName, _options.ExchangeName, eventType, cancellationToken: cancellationToken).ConfigureAwait(false);

        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.ReceivedAsync += async (_, args) =>
        {
            try
            {
                var json = Encoding.UTF8.GetString(args.Body.Span);
                var @event = JsonSerializer.Deserialize<IntegrationEvent>(json, JsonDefaults.Options);

                if (@event is not null)
                {
                    await handler(@event, cancellationToken).ConfigureAwait(false);
                }

                await channel.BasicAckAsync(args.DeliveryTag, multiple: false, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                // Unparsable payloads will never succeed - dead-letter immediately.
                _logger.LogError(ex, "Discarding malformed message on {Queue}", queueName);
                await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handler failed for {Queue}; requeueing", queueName);
                await channel.BasicNackAsync(args.DeliveryTag, multiple: false, requeue: true, cancellationToken).ConfigureAwait(false);
            }
        };

        await channel.BasicConsumeAsync(queueName, autoAck: false, consumer: consumer, cancellationToken: cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Subscribed to {EventType} on queue {Queue}", eventType, queueName);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);
            return channel.IsOpen;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RabbitMQ health check failed");
            return false;
        }
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_channel is { IsOpen: true })
            {
                return _channel;
            }

            var factory = new ConnectionFactory
            {
                Uri = new Uri(_options.ConnectionString),
                AutomaticRecoveryEnabled = true,
                NetworkRecoveryInterval = TimeSpan.FromSeconds(10)
            };

            _connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            _channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

            await _channel.ExchangeDeclareAsync(
                _options.ExchangeName, ExchangeType.Topic, durable: true, autoDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            await _channel.ExchangeDeclareAsync(
                _options.DeadLetterExchange, ExchangeType.Topic, durable: true, autoDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // Bounds how many unacknowledged messages one consumer holds.
            await _channel.BasicQosAsync(0, (ushort)_options.PrefetchCount, global: false, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Connected to RabbitMQ exchange {Exchange}", _options.ExchangeName);
            return _channel;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }

        _connectionGate.Dispose();
    }
}
