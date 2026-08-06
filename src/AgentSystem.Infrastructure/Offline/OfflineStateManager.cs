using System.Collections.Concurrent;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.Offline;

/// <summary>
/// Tracks reachability per provider and rolls it up into a single system-wide
/// connectivity state.
///
/// * Online   - at least one non-local provider is reachable.
/// * Degraded - only local providers are reachable.
/// * Offline  - nothing is reachable.
///
/// Results are cached for a short window so the request path never pays for a
/// network probe; a background monitor refreshes them.
/// </summary>
public sealed class OfflineStateManager : IOfflineStateManager
{
    /// <summary>How long a cached reachability result is trusted.</summary>
    private static readonly TimeSpan ProbeCacheWindow = TimeSpan.FromSeconds(15);

    /// <summary>Consecutive failures before a provider is treated as down.</summary>
    private const int FailureThreshold = 3;

    private readonly IAIProviderFactory _providers;
    private readonly AIProviders.AiOptions _options;
    private readonly ILogger<OfflineStateManager> _logger;
    private readonly ConcurrentDictionary<string, ProviderState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    private ConnectivityState _state = ConnectivityState.Online;

    public OfflineStateManager(
        IAIProviderFactory providers,
        IOptions<AIProviders.AiOptions> options,
        ILogger<OfflineStateManager> logger)
    {
        _providers = providers;
        _options = options.Value;
        _logger = logger;
    }

    public ConnectivityState State => _state;

    public event EventHandler<ConnectivityChangedEventArgs>? ConnectivityChanged;

    public async Task<bool> CanReachAsync(string providerKey, CancellationToken cancellationToken = default)
    {
        var state = _states.GetOrAdd(providerKey, _ => new ProviderState());

        if (state.IsFresh(DateTimeOffset.UtcNow, ProbeCacheWindow))
        {
            return state.IsReachable;
        }

        var reachable = await ProbeProviderAsync(providerKey, cancellationToken).ConfigureAwait(false);
        return reachable;
    }

    public async Task<ConnectivityState> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var health = await _providers.CheckAllAsync(cancellationToken).ConfigureAwait(false);

        foreach (var entry in health)
        {
            var state = _states.GetOrAdd(entry.ProviderKey, _ => new ProviderState());
            state.Record(entry.IsAvailable, FailureThreshold);
        }

        var remoteReachable = health.Any(h => h.IsAvailable && !IsLocal(h.ProviderKey));
        var localReachable = health.Any(h => h.IsAvailable && IsLocal(h.ProviderKey));

        var resolved = remoteReachable
            ? ConnectivityState.Online
            : localReachable
                ? ConnectivityState.Degraded
                : ConnectivityState.Offline;

        Transition(resolved, null);
        return resolved;
    }

    public void ReportSuccess(string providerKey)
    {
        var state = _states.GetOrAdd(providerKey, _ => new ProviderState());
        var wasDown = !state.IsReachable;
        state.Record(true, FailureThreshold);

        if (wasDown)
        {
            _logger.LogInformation("Provider {ProviderKey} recovered", providerKey);
            RecomputeState(providerKey);
        }
    }

    public void ReportFailure(string providerKey, Exception exception)
    {
        var state = _states.GetOrAdd(providerKey, _ => new ProviderState());
        var wasUp = state.IsReachable;
        state.Record(false, FailureThreshold);

        if (wasUp && !state.IsReachable)
        {
            _logger.LogWarning(
                exception,
                "Provider {ProviderKey} marked unreachable after {Threshold} consecutive failures",
                providerKey, FailureThreshold);

            RecomputeState(providerKey);
        }
    }

    private async Task<bool> ProbeProviderAsync(string providerKey, CancellationToken cancellationToken)
    {
        var state = _states.GetOrAdd(providerKey, _ => new ProviderState());

        try
        {
            var reachable = await _providers.Get(providerKey).IsAvailableAsync(cancellationToken).ConfigureAwait(false);
            state.Record(reachable, FailureThreshold);
            return reachable;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Probe for {ProviderKey} threw", providerKey);
            state.Record(false, FailureThreshold);
            return false;
        }
    }

    /// <summary>Derives the aggregate state from the per-provider states already held.</summary>
    private void RecomputeState(string? triggeringProvider)
    {
        var reachable = _states.Where(p => p.Value.IsReachable).Select(p => p.Key).ToArray();

        var resolved = reachable.Any(k => !IsLocal(k))
            ? ConnectivityState.Online
            : reachable.Length > 0
                ? ConnectivityState.Degraded
                : ConnectivityState.Offline;

        Transition(resolved, triggeringProvider);
    }

    private void Transition(ConnectivityState target, string? providerKey)
    {
        ConnectivityState previous;

        lock (_gate)
        {
            if (_state == target)
            {
                return;
            }

            previous = _state;
            _state = target;
        }

        _logger.LogWarning("Connectivity changed {From} -> {To}", previous, target);
        ConnectivityChanged?.Invoke(this, new ConnectivityChangedEventArgs(previous, target, providerKey));
    }

    private bool IsLocal(string providerKey)
        => _options.Providers.TryGetValue(providerKey, out var options) && options.IsLocal;

    private sealed class ProviderState
    {
        private int _consecutiveFailures;

        public bool IsReachable { get; private set; } = true;

        public DateTimeOffset LastCheckedAt { get; private set; } = DateTimeOffset.MinValue;

        public bool IsFresh(DateTimeOffset now, TimeSpan window) => now - LastCheckedAt < window;

        public void Record(bool reachable, int failureThreshold)
        {
            LastCheckedAt = DateTimeOffset.UtcNow;

            if (reachable)
            {
                _consecutiveFailures = 0;
                IsReachable = true;
                return;
            }

            _consecutiveFailures++;

            // One blip does not take a provider out of rotation.
            if (_consecutiveFailures >= failureThreshold)
            {
                IsReachable = false;
            }
        }
    }
}
