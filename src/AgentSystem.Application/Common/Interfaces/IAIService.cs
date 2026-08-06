using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;

namespace AgentSystem.Application.Common.Interfaces;

/// <summary>
/// The single abstraction every AI back-end implements. Agents depend on this
/// and never on a vendor SDK, so a provider can be swapped by configuration
/// alone. Decorators (caching, resilience, offline failover) implement the same
/// interface and wrap a concrete provider.
/// </summary>
public interface IAIService
{
    /// <summary>Stable key this provider is registered under, e.g. <c>ollama</c>.</summary>
    string ProviderKey { get; }

    AiProviderKind Kind { get; }

    /// <summary>True for locally hosted models that keep serving while the network is down.</summary>
    bool SupportsOfflineOperation { get; }

    Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Yields partial responses as they arrive. The final element carries the
    /// aggregated usage and a non-partial flag.
    /// </summary>
    IAsyncEnumerable<AIResponse> StreamAsync(AIRequest request, CancellationToken cancellationToken = default);

    Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken cancellationToken = default);

    /// <summary>Asks the model to pick and populate one of the supplied functions.</summary>
    Task<FunctionCallResponse> ExecuteFunctionAsync(FunctionCallRequest request, CancellationToken cancellationToken = default);

    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves a provider by key, with failover ordering. Registered providers come
/// from the <c>AI:Providers</c> configuration section.
/// </summary>
public interface IAIProviderFactory
{
    /// <summary>Resolves by key; falls back to the configured default when null.</summary>
    IAIService Get(string? providerKey = null);

    IReadOnlyCollection<string> RegisteredKeys { get; }

    bool IsRegistered(string providerKey);

    /// <summary>
    /// Providers to try, in order, when <paramref name="preferredKey"/> is
    /// unavailable. Local providers are placed last so they act as the
    /// offline safety net.
    /// </summary>
    IReadOnlyList<IAIService> GetFailoverChain(string? preferredKey = null);

    Task<IReadOnlyList<ProviderHealth>> CheckAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>Tracks connectivity and decides whether a call should go out or be queued.</summary>
public interface IOfflineStateManager
{
    ConnectivityState State { get; }

    bool IsOnline => State == ConnectivityState.Online;

    /// <summary>Fast, cached check used on the request path.</summary>
    Task<bool> CanReachAsync(string providerKey, CancellationToken cancellationToken = default);

    /// <summary>Forces an immediate probe of every provider and updates <see cref="State"/>.</summary>
    Task<ConnectivityState> ProbeAsync(CancellationToken cancellationToken = default);

    void ReportSuccess(string providerKey);

    void ReportFailure(string providerKey, Exception exception);

    event EventHandler<ConnectivityChangedEventArgs>? ConnectivityChanged;
}

public sealed class ConnectivityChangedEventArgs(ConnectivityState from, ConnectivityState to, string? providerKey) : EventArgs
{
    public ConnectivityState From { get; } = from;
    public ConnectivityState To { get; } = to;
    public string? ProviderKey { get; } = providerKey;
}

/// <summary>
/// Durable, priority-ordered store for requests that could not be served
/// immediately. Backed by SQLite so it survives a process restart.
/// </summary>
public interface IOfflineQueue
{
    Task<Guid> EnqueueAsync(AIRequest request, string providerKey, CancellationToken cancellationToken = default);

    /// <summary>Claims up to <paramref name="maxItems"/> due requests, highest priority first.</summary>
    Task<IReadOnlyList<QueuedRequestSnapshot>> DequeueBatchAsync(int maxItems, CancellationToken cancellationToken = default);

    Task CompleteAsync(Guid queueItemId, AIResponse response, CancellationToken cancellationToken = default);

    Task FailAsync(Guid queueItemId, string error, CancellationToken cancellationToken = default);

    Task<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns dead-lettered items to the pending queue.</summary>
    Task<int> ReplayDeadLetterAsync(int maxItems, CancellationToken cancellationToken = default);

    Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default);
}

public sealed record QueuedRequestSnapshot(
    Guid Id,
    string ProviderKey,
    AIRequest Request,
    RequestPriority Priority,
    int AttemptCount,
    DateTimeOffset EnqueuedAt);

public sealed record QueueStatistics(int Pending, int Processing, int Failed, int DeadLettered, DateTimeOffset? OldestPendingAt);
