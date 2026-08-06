using System.Diagnostics;
using System.Diagnostics.Metrics;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Constants;

namespace AgentSystem.Infrastructure.Observability;

/// <summary>
/// OpenTelemetry instrument set.
///
/// Every instrument is created once and reused; tags are low-cardinality by
/// design (agent name, provider key, capability) because unbounded tag values
/// are what make a metrics backend fall over.
/// </summary>
public sealed class AgentMetrics : IAgentMetrics, IDisposable
{
    private readonly Meter _meter;

    private readonly Histogram<double> _executionDuration;
    private readonly Counter<long> _executionCount;
    private readonly Counter<long> _tokenCount;
    private readonly Counter<double> _cost;
    private readonly Histogram<double> _providerLatency;
    private readonly Counter<long> _cacheAccess;
    private readonly Counter<long> _rateLimitRejections;
    private readonly ObservableGauge<int> _queueDepth;

    private int _currentQueueDepth;

    public AgentMetrics()
    {
        _meter = new Meter(Telemetry.MeterName, "1.0.0");

        _executionDuration = _meter.CreateHistogram<double>(
            "agent.execution.duration", unit: "ms", description: "Wall-clock duration of an agent execution.");

        _executionCount = _meter.CreateCounter<long>(
            "agent.execution.count", description: "Number of agent executions, tagged by outcome.");

        _tokenCount = _meter.CreateCounter<long>(
            "ai.tokens", unit: "{token}", description: "Model tokens consumed, tagged by direction.");

        _cost = _meter.CreateCounter<double>(
            "ai.cost.estimated", description: "Estimated model spend in the provider's billing currency.");

        _providerLatency = _meter.CreateHistogram<double>(
            "ai.provider.latency", unit: "ms", description: "Round-trip latency of an AI provider call.");

        _cacheAccess = _meter.CreateCounter<long>(
            "cache.access", description: "Cache reads, tagged hit or miss.");

        _rateLimitRejections = _meter.CreateCounter<long>(
            "ratelimit.rejected", description: "Requests refused by a rate limiter.");

        _queueDepth = _meter.CreateObservableGauge(
            "offline.queue.depth", () => _currentQueueDepth, description: "Requests waiting in the offline queue.");
    }

    /// <summary>Trace source for spans raised by the agent pipeline.</summary>
    public static ActivitySource ActivitySource { get; } = new(Telemetry.ActivitySourceName, "1.0.0");

    public void RecordExecution(string agentName, string capability, long durationMs, bool succeeded)
    {
        var tags = new TagList
        {
            { "agent", agentName },
            { "capability", capability },
            { "outcome", succeeded ? "success" : "failure" }
        };

        _executionDuration.Record(durationMs, tags);
        _executionCount.Add(1, tags);
    }

    public void RecordTokens(string providerKey, string model, int promptTokens, int completionTokens)
    {
        _tokenCount.Add(promptTokens, new TagList { { "provider", providerKey }, { "model", model }, { "direction", "prompt" } });
        _tokenCount.Add(completionTokens, new TagList { { "provider", providerKey }, { "model", model }, { "direction", "completion" } });
    }

    public void RecordCost(string providerKey, decimal cost)
        => _cost.Add((double)cost, new TagList { { "provider", providerKey } });

    public void RecordProviderLatency(string providerKey, long latencyMs, bool succeeded)
        => _providerLatency.Record(latencyMs, new TagList
        {
            { "provider", providerKey },
            { "outcome", succeeded ? "success" : "failure" }
        });

    public void RecordCacheHit(string cacheName, bool hit)
        => _cacheAccess.Add(1, new TagList { { "cache", cacheName }, { "result", hit ? "hit" : "miss" } });

    /// <summary>Latched value read by the observable gauge on each collection cycle.</summary>
    public void RecordQueueDepth(int depth) => Interlocked.Exchange(ref _currentQueueDepth, depth);

    public void RecordRateLimitRejection(string scope)
        => _rateLimitRejections.Add(1, new TagList { { "scope", scope } });

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Metrics sink used when telemetry is disabled, and in unit tests. Every
/// method is a no-op, so instrumentation calls stay unconditional at the call site.
/// </summary>
public sealed class NullAgentMetrics : IAgentMetrics
{
    public void RecordExecution(string agentName, string capability, long durationMs, bool succeeded)
    {
    }

    public void RecordTokens(string providerKey, string model, int promptTokens, int completionTokens)
    {
    }

    public void RecordCost(string providerKey, decimal cost)
    {
    }

    public void RecordProviderLatency(string providerKey, long latencyMs, bool succeeded)
    {
    }

    public void RecordCacheHit(string cacheName, bool hit)
    {
    }

    public void RecordQueueDepth(int depth)
    {
    }

    public void RecordRateLimitRejection(string scope)
    {
    }
}
