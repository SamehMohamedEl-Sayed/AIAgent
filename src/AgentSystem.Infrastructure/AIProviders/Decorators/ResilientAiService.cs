using System.Runtime.CompilerServices;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Constants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.AIProviders.Decorators;

/// <summary>
/// Wraps a provider with the behaviour that should apply to every AI call
/// regardless of which back-end serves it:
///
/// 1. response caching for repeatable requests;
/// 2. failover to the next provider in the chain when one is unreachable;
/// 3. durable queueing when nothing is reachable at all.
///
/// The decorator implements <see cref="IAIService"/> itself, so callers cannot
/// tell whether they hold a raw provider or a decorated one.
/// </summary>
public sealed class ResilientAiService : IAIService
{
    private readonly IAIService _inner;
    private readonly IAIProviderFactory _factory;
    private readonly IOfflineStateManager _offline;
    private readonly IOfflineQueue _queue;
    private readonly ICacheService _cache;
    private readonly IAgentMetrics _metrics;
    private readonly AiOptions _options;
    private readonly ILogger<ResilientAiService> _logger;

    public ResilientAiService(
        IAIService inner,
        IAIProviderFactory factory,
        IOfflineStateManager offline,
        IOfflineQueue queue,
        ICacheService cache,
        IAgentMetrics metrics,
        IOptions<AiOptions> options,
        ILogger<ResilientAiService> logger)
    {
        _inner = inner;
        _factory = factory;
        _offline = offline;
        _queue = queue;
        _cache = cache;
        _metrics = metrics;
        _options = options.Value;
        _logger = logger;
    }

    public string ProviderKey => _inner.ProviderKey;

    public AiProviderKind Kind => _inner.Kind;

    public bool SupportsOfflineOperation => _inner.SupportsOfflineOperation;

    public async Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default)
    {
        if (await TryServeFromCacheAsync(request, cancellationToken).ConfigureAwait(false) is { } cached)
        {
            return cached;
        }

        // Try the preferred provider first, then each fallback in turn.
        var chain = BuildAttemptChain(request);
        AIResponse? lastFailure = null;

        foreach (var provider in chain)
        {
            if (!await _offline.CanReachAsync(provider.ProviderKey, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogDebug("Skipping unreachable provider {ProviderKey}", provider.ProviderKey);
                continue;
            }

            var response = await provider.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
            _metrics.RecordProviderLatency(provider.ProviderKey, response.LatencyMs, response.IsSuccess);

            if (response.IsSuccess)
            {
                _offline.ReportSuccess(provider.ProviderKey);
                await CacheAsync(request, response, cancellationToken).ConfigureAwait(false);
                return response;
            }

            lastFailure = response;

            // Only infrastructure failures justify moving to the next provider;
            // a rejected prompt would be rejected everywhere.
            if (!IsFailoverWorthy(response.ErrorCode))
            {
                return response;
            }

            _offline.ReportFailure(provider.ProviderKey, new InvalidOperationException(response.ErrorMessage ?? response.ErrorCode));
            _logger.LogWarning(
                "Provider {ProviderKey} failed with {ErrorCode}; trying the next in the chain",
                provider.ProviderKey, response.ErrorCode);
        }

        return await HandleExhaustedChainAsync(request, lastFailure, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AIResponse> StreamAsync(
        AIRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Streaming is not cached and not queued: a partial stream cannot be
        // meaningfully replayed later. It does still fail over.
        foreach (var provider in BuildAttemptChain(request))
        {
            if (!await _offline.CanReachAsync(provider.ProviderKey, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var failed = false;

            await foreach (var chunk in provider.StreamAsync(request, cancellationToken).ConfigureAwait(false))
            {
                if (!chunk.IsSuccess)
                {
                    failed = true;
                    _offline.ReportFailure(provider.ProviderKey, new InvalidOperationException(chunk.ErrorMessage ?? "stream failed"));
                    break;
                }

                yield return chunk;
            }

            if (!failed)
            {
                _offline.ReportSuccess(provider.ProviderKey);
                yield break;
            }
        }

        yield return AIResponse.Failure(
            "provider.unavailable",
            "No configured provider could serve the streaming request.",
            ProviderKey);
    }

    public async Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken cancellationToken = default)
    {
        foreach (var provider in _factory.GetFailoverChain(ProviderKey))
        {
            if (!await _offline.CanReachAsync(provider.ProviderKey, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var response = await provider.CreateEmbeddingAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.IsSuccess)
            {
                _offline.ReportSuccess(provider.ProviderKey);
                return response;
            }

            // A provider without an embeddings endpoint is not "down" - move on quietly.
            if (response.ErrorCode != "provider.embeddings_unsupported")
            {
                _offline.ReportFailure(provider.ProviderKey, new InvalidOperationException(response.ErrorMessage ?? "embedding failed"));
            }
        }

        return EmbeddingResponse.Failure(
            "provider.unavailable",
            "No configured provider could produce embeddings.",
            ProviderKey);
    }

    public Task<FunctionCallResponse> ExecuteFunctionAsync(FunctionCallRequest request, CancellationToken cancellationToken = default)
        => _inner.ExecuteFunctionAsync(request, cancellationToken);

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
        => _inner.IsAvailableAsync(cancellationToken);

    public Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
        => _inner.GetAvailableModelsAsync(cancellationToken);

    // -----------------------------------------------------------------------
    // Internals
    // -----------------------------------------------------------------------

    private IReadOnlyList<IAIService> BuildAttemptChain(AIRequest request)
    {
        var chain = new List<IAIService> { _inner };

        chain.AddRange(_factory
            .GetFailoverChain(ProviderKey)
            .Where(p => !string.Equals(p.ProviderKey, ProviderKey, StringComparison.OrdinalIgnoreCase)));

        return chain;
    }

    private async Task<AIResponse?> TryServeFromCacheAsync(AIRequest request, CancellationToken cancellationToken)
    {
        if (!IsCacheable(request))
        {
            return null;
        }

        var key = CacheKeys.AiResponse(request.ComputeCacheKey());
        var cached = await _cache.GetAsync<AIResponse>(key, cancellationToken).ConfigureAwait(false);

        _metrics.RecordCacheHit("ai-response", cached is not null);

        return cached is null ? null : cached with { FromCache = true };
    }

    private async Task CacheAsync(AIRequest request, AIResponse response, CancellationToken cancellationToken)
    {
        if (!IsCacheable(request))
        {
            return;
        }

        await _cache.SetAsync(
            CacheKeys.AiResponse(request.ComputeCacheKey()),
            response,
            TimeSpan.FromSeconds(_options.Cache.TtlSeconds),
            null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Only low-temperature, tool-free requests are cached: a creative or
    /// tool-invoking call is expected to differ between runs.
    /// </summary>
    private bool IsCacheable(AIRequest request)
        => _options.Cache.Enabled
           && !request.BypassCache
           && request.Temperature <= _options.Cache.MaxTemperatureToCache
           && request.Functions is null or { Count: 0 };

    private static bool IsFailoverWorthy(string? errorCode)
        => errorCode is "provider.unavailable" or "provider.timeout" or "provider.rate_limited" or "provider.failed";

    /// <summary>
    /// Every provider failed. Depending on configuration the request is either
    /// parked in the durable queue for later, or returned as a failure.
    /// </summary>
    private async Task<AIResponse> HandleExhaustedChainAsync(AIRequest request, AIResponse? lastFailure, CancellationToken cancellationToken)
    {
        if (_options.Offline is { Enabled: true, QueueWhenOffline: true })
        {
            var queueItemId = await _queue.EnqueueAsync(request, ProviderKey, cancellationToken).ConfigureAwait(false);

            _logger.LogWarning(
                "All providers exhausted; request queued as {QueueItemId} for later processing", queueItemId);

            return new AIResponse
            {
                Content = "The request has been queued and will be processed once a provider becomes reachable.",
                ProviderKey = ProviderKey,
                Queued = true,
                FinishReason = FinishReason.Stop,
                Metadata = new Dictionary<string, string> { ["queueItemId"] = queueItemId.ToString() }
            };
        }

        return lastFailure ?? AIResponse.Failure(
            "provider.unavailable",
            "No configured AI provider is currently reachable.",
            ProviderKey);
    }
}
