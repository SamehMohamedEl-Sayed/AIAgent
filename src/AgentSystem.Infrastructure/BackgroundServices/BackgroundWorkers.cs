using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Infrastructure.AIProviders;
using AgentSystem.Infrastructure.Persistence;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.BackgroundServices;

/// <summary>
/// Base for the polling workers. It swallows and logs exceptions so a transient
/// failure never terminates the host, and honours shutdown promptly.
/// </summary>
public abstract class PollingBackgroundService : BackgroundService
{
    protected PollingBackgroundService(IServiceScopeFactory scopeFactory, ILogger logger)
    {
        ScopeFactory = scopeFactory;
        Logger = logger;
    }

    protected IServiceScopeFactory ScopeFactory { get; }

    protected ILogger Logger { get; }

    protected abstract TimeSpan Interval { get; }

    /// <summary>Delay before the first tick, so startup is not competing with request traffic.</summary>
    protected virtual TimeSpan StartupDelay => TimeSpan.FromSeconds(10);

    protected abstract Task TickAsync(IServiceProvider services, CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Logger.LogInformation("{Worker} starting; interval {Interval}", GetType().Name, Interval);

        try
        {
            await Task.Delay(StartupDelay, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = ScopeFactory.CreateScope();
                await TickAsync(scope.ServiceProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Keep the loop alive: an outage in a dependency must not kill the worker.
                Logger.LogError(ex, "{Worker} tick failed; continuing", GetType().Name);
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Logger.LogInformation("{Worker} stopped", GetType().Name);
    }
}

/// <summary>
/// Drains the durable offline queue once providers are reachable again, and
/// keeps the queue-depth gauge current.
/// </summary>
public sealed class OfflineQueueProcessor : PollingBackgroundService
{
    private readonly OfflineOptions _options;

    public OfflineQueueProcessor(
        IServiceScopeFactory scopeFactory,
        IOptions<AiOptions> options,
        ILogger<OfflineQueueProcessor> logger)
        : base(scopeFactory, logger)
        => _options = options.Value.Offline;

    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(5, _options.QueueProcessIntervalSeconds));

    protected override async Task TickAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var queue = services.GetRequiredService<IOfflineQueue>();
        var metrics = services.GetRequiredService<IAgentMetrics>();
        var offline = services.GetRequiredService<IOfflineStateManager>();
        var providers = services.GetRequiredService<IAIProviderFactory>();

        var statistics = await queue.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        metrics.RecordQueueDepth(statistics.Pending);

        if (statistics.Pending == 0)
        {
            return;
        }

        // Nothing is reachable - leave the items queued rather than burning attempts.
        if (offline.State == Domain.Enums.ConnectivityState.Offline)
        {
            Logger.LogDebug("{Pending} request(s) queued while offline; deferring", statistics.Pending);
            return;
        }

        var batch = await queue.DequeueBatchAsync(_options.QueueBatchSize, cancellationToken).ConfigureAwait(false);

        foreach (var item in batch)
        {
            try
            {
                var response = await providers
                    .Get(item.ProviderKey)
                    .GenerateAsync(item.Request, cancellationToken)
                    .ConfigureAwait(false);

                if (response.IsSuccess && !response.Queued)
                {
                    await queue.CompleteAsync(item.Id, response, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await queue.FailAsync(item.Id, response.ErrorMessage ?? "The provider is still unavailable.", cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await queue.FailAsync(item.Id, ex.Message, cancellationToken).ConfigureAwait(false);
            }
        }

        Logger.LogInformation("Processed {Count} queued AI request(s)", batch.Count);
    }
}

/// <summary>Polls provider reachability so the request path always reads a warm value.</summary>
public sealed class ConnectivityMonitor : PollingBackgroundService
{
    private readonly OfflineOptions _options;

    public ConnectivityMonitor(
        IServiceScopeFactory scopeFactory,
        IOptions<AiOptions> options,
        ILogger<ConnectivityMonitor> logger)
        : base(scopeFactory, logger)
        => _options = options.Value.Offline;

    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(10, _options.HealthCheckIntervalSeconds));

    protected override TimeSpan StartupDelay => TimeSpan.FromSeconds(5);

    protected override async Task TickAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var offline = services.GetRequiredService<IOfflineStateManager>();
        await offline.ProbeAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Delivers due webhook payloads, including scheduled retries.</summary>
public sealed class WebhookDeliveryWorker : PollingBackgroundService
{
    public WebhookDeliveryWorker(IServiceScopeFactory scopeFactory, ILogger<WebhookDeliveryWorker> logger)
        : base(scopeFactory, logger)
    {
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(10);

    protected override async Task TickAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var dispatcher = services.GetRequiredService<IWebhookDispatcher>();
        var delivered = await dispatcher.ProcessPendingAsync(50, cancellationToken).ConfigureAwait(false);

        if (delivered > 0)
        {
            Logger.LogDebug("Attempted {Count} webhook delivery(ies)", delivered);
        }
    }
}

/// <summary>
/// Transactional outbox relay: moves committed domain events onto the message
/// bus and out to webhook subscribers.
///
/// Delivery is at-least-once - a crash after publishing but before marking the
/// row processed replays the event, so consumers must be idempotent.
/// </summary>
public sealed class OutboxRelay : PollingBackgroundService
{
    private const int BatchSize = 100;

    /// <summary>A row that keeps failing is abandoned rather than blocking the queue head.</summary>
    private const int MaxAttempts = 10;

    public OutboxRelay(IServiceScopeFactory scopeFactory, ILogger<OutboxRelay> logger)
        : base(scopeFactory, logger)
    {
    }

    protected override TimeSpan Interval => TimeSpan.FromSeconds(5);

    protected override async Task TickAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var context = services.GetRequiredService<ApplicationDbContext>();
        var bus = services.GetRequiredService<IMessageBus>();
        var webhooks = services.GetRequiredService<IWebhookDispatcher>();

        var pending = await context.OutboxMessages
            .Where(m => m.ProcessedOn == null && m.AttemptCount < MaxAttempts)
            .OrderBy(m => m.OccurredOn)
            .Take(BatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (pending.Count == 0)
        {
            return;
        }

        foreach (var message in pending)
        {
            try
            {
                var integrationEvent = new IntegrationEvent(
                    message.Id,
                    message.Type,
                    message.Payload,
                    message.OccurredOn,
                    message.TenantId,
                    message.CorrelationId,
                    message.SchemaVersion);

                await bus.PublishAsync(integrationEvent, cancellationToken).ConfigureAwait(false);

                var payload = message.Payload.FromJson<Dictionary<string, object?>>() ?? [];
                await webhooks.DispatchAsync(message.Type, payload, message.TenantId, cancellationToken).ConfigureAwait(false);

                message.MarkProcessed();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message.MarkFailed(ex.Message);

                Logger.LogError(
                    ex, "Outbox relay failed for {Type} ({Id}), attempt {Attempt}",
                    message.Type, message.Id, message.AttemptCount);
            }
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        Logger.LogDebug("Relayed {Count} outbox message(s)", pending.Count);
    }
}

/// <summary>Housekeeping: trims processed outbox rows and expired queue entries.</summary>
public sealed class MaintenanceWorker : PollingBackgroundService
{
    /// <summary>Processed outbox rows are kept this long for troubleshooting.</summary>
    private static readonly TimeSpan OutboxRetention = TimeSpan.FromDays(7);

    public MaintenanceWorker(IServiceScopeFactory scopeFactory, ILogger<MaintenanceWorker> logger)
        : base(scopeFactory, logger)
    {
    }

    protected override TimeSpan Interval => TimeSpan.FromHours(1);

    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(2);

    protected override async Task TickAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var context = services.GetRequiredService<ApplicationDbContext>();
        var queue = services.GetRequiredService<IOfflineQueue>();

        var cutoff = DateTimeOffset.UtcNow.Subtract(OutboxRetention);

        var removed = await context.OutboxMessages
            .Where(m => m.ProcessedOn != null && m.ProcessedOn < cutoff)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        var purged = await queue.PurgeExpiredAsync(cancellationToken).ConfigureAwait(false);

        if (removed > 0 || purged > 0)
        {
            Logger.LogInformation("Maintenance removed {Outbox} outbox row(s) and {Queue} queue row(s)", removed, purged);
        }
    }
}
