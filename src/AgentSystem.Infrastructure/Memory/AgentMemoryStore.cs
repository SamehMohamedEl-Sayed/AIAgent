using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Memory;

/// <summary>
/// Two-layer agent memory.
///
/// * Short-term: key/value entries scoped to an agent (and optionally a
///   conversation), held in the distributed cache with a TTL. Fast, exact recall.
/// * Long-term: the same entries embedded into the vector store, so an agent
///   can recall by meaning rather than by key.
///
/// Writes go to both layers; <see cref="RecallAsync"/> reads the short-term
/// layer and <see cref="SearchAsync"/> the long-term one.
/// </summary>
public sealed class AgentMemoryStore : IMemoryStore
{
    private const string KeyPrefix = "agentsystem:memory";

    /// <summary>Default lifetime for a short-term entry.</summary>
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(12);

    private readonly ICacheService _cache;
    private readonly IVectorStore _vectors;
    private readonly IAIProviderFactory _providers;
    private readonly ILogger<AgentMemoryStore> _logger;

    public AgentMemoryStore(
        ICacheService cache,
        IVectorStore vectors,
        IAIProviderFactory providers,
        ILogger<AgentMemoryStore> logger)
    {
        _cache = cache;
        _vectors = vectors;
        _providers = providers;
        _logger = logger;
    }

    public async Task RememberAsync(
        Guid agentId,
        string key,
        string value,
        TimeSpan? ttl = null,
        Guid? conversationId = null,
        CancellationToken cancellationToken = default)
    {
        var entry = new MemoryEntry(key, value, DateTimeOffset.UtcNow);

        await _cache.SetAsync(BuildKey(agentId, key, conversationId), entry, ttl ?? DefaultTtl, null, cancellationToken)
            .ConfigureAwait(false);

        // Maintain an index of live keys so recent-entry listing works without
        // a cache scan, which Redis does not offer cheaply.
        await AppendToIndexAsync(agentId, key, conversationId, cancellationToken).ConfigureAwait(false);

        await EmbedForLongTermAsync(agentId, key, value, conversationId, cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> RecallAsync(Guid agentId, string key, Guid? conversationId = null, CancellationToken cancellationToken = default)
        => _cache.GetAsync<MemoryEntry>(BuildKey(agentId, key, conversationId), cancellationToken)
            .ContinueWith(t => t.Result?.Value, cancellationToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    /// <summary>Semantic recall over long-term memory, scoped to this agent.</summary>
    public async Task<IReadOnlyList<MemoryEntry>> SearchAsync(Guid agentId, string query, int topK = 5, CancellationToken cancellationToken = default)
    {
        var embedding = await EmbedAsync(query, cancellationToken).ConfigureAwait(false);

        if (embedding is null)
        {
            return [];
        }

        var matches = await _vectors.SearchAsync(
            embedding,
            new VectorSearchOptions
            {
                TopK = topK,
                MinScore = 0.25d,
                MetadataFilter = new Dictionary<string, string>
                {
                    ["kind"] = "agent-memory",
                    ["agentId"] = agentId.ToString()
                }
            },
            cancellationToken).ConfigureAwait(false);

        return
        [
            .. matches.Select(m => new MemoryEntry(
                m.Metadata?.GetValueOrDefault("key") ?? m.Id.ToString(),
                m.Text,
                DateTimeOffset.UtcNow,
                m.Score,
                m.Metadata))
        ];
    }

    public async Task<IReadOnlyList<MemoryEntry>> GetRecentAsync(
        Guid agentId,
        int take = 20,
        Guid? conversationId = null,
        CancellationToken cancellationToken = default)
    {
        var index = await _cache.GetAsync<List<string>>(BuildIndexKey(agentId, conversationId), cancellationToken).ConfigureAwait(false) ?? [];

        var entries = new List<MemoryEntry>(Math.Min(take, index.Count));

        // Newest first; the index is append-ordered.
        foreach (var key in Enumerable.Reverse(index).Take(take))
        {
            var entry = await _cache.GetAsync<MemoryEntry>(BuildKey(agentId, key, conversationId), cancellationToken).ConfigureAwait(false);

            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    public async Task ForgetAsync(Guid agentId, string key, Guid? conversationId = null, CancellationToken cancellationToken = default)
    {
        await _cache.RemoveAsync(BuildKey(agentId, key, conversationId), cancellationToken).ConfigureAwait(false);

        var indexKey = BuildIndexKey(agentId, conversationId);
        var index = await _cache.GetAsync<List<string>>(indexKey, cancellationToken).ConfigureAwait(false);

        if (index is not null && index.Remove(key))
        {
            await _cache.SetAsync(indexKey, index, DefaultTtl, null, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ClearAsync(Guid agentId, Guid? conversationId = null, CancellationToken cancellationToken = default)
    {
        var indexKey = BuildIndexKey(agentId, conversationId);
        var index = await _cache.GetAsync<List<string>>(indexKey, cancellationToken).ConfigureAwait(false) ?? [];

        foreach (var key in index)
        {
            await _cache.RemoveAsync(BuildKey(agentId, key, conversationId), cancellationToken).ConfigureAwait(false);
        }

        await _cache.RemoveAsync(indexKey, cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Cleared {Count} memory entr(ies) for agent {AgentId}", index.Count, agentId);
    }

    private async Task AppendToIndexAsync(Guid agentId, string key, Guid? conversationId, CancellationToken cancellationToken)
    {
        var indexKey = BuildIndexKey(agentId, conversationId);
        var index = await _cache.GetAsync<List<string>>(indexKey, cancellationToken).ConfigureAwait(false) ?? [];

        index.Remove(key);
        index.Add(key);

        // Bound the index so a chatty agent cannot grow it without limit.
        if (index.Count > 500)
        {
            index.RemoveRange(0, index.Count - 500);
        }

        await _cache.SetAsync(indexKey, index, DefaultTtl, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the entry to long-term memory. Failure here is not fatal: the agent
    /// keeps its short-term recall and only loses semantic search over this item.
    /// </summary>
    private async Task EmbedForLongTermAsync(Guid agentId, string key, string value, Guid? conversationId, CancellationToken cancellationToken)
    {
        try
        {
            var embedding = await EmbedAsync($"{key}: {value}", cancellationToken).ConfigureAwait(false);

            if (embedding is null)
            {
                return;
            }

            await _vectors.UpsertAsync(
            [
                new VectorRecord(
                    // A deterministic id means re-remembering a key updates rather than duplicates.
                    DeterministicId(agentId, key, conversationId),
                    embedding,
                    value,
                    null,
                    null,
                    new Dictionary<string, string>
                    {
                        ["kind"] = "agent-memory",
                        ["agentId"] = agentId.ToString(),
                        ["key"] = key,
                        ["conversationId"] = conversationId?.ToString() ?? string.Empty
                    })
            ], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Long-term memory write failed for agent {AgentId} key {Key}", agentId, key);
        }
    }

    private async Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        var response = await _providers.Get()
            .CreateEmbeddingAsync(new EmbeddingRequest { Inputs = [text] }, cancellationToken)
            .ConfigureAwait(false);

        return response.IsSuccess && response.Embeddings.Count > 0 ? response.Embeddings[0] : null;
    }

    private static Guid DeterministicId(Guid agentId, string key, Guid? conversationId)
    {
        var material = $"{agentId}|{conversationId}|{key}";
        var hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(material));
        return new Guid(hash);
    }

    private static string BuildKey(Guid agentId, string key, Guid? conversationId)
        => conversationId is null
            ? $"{KeyPrefix}:{agentId}:{key}"
            : $"{KeyPrefix}:{agentId}:{conversationId}:{key}";

    private static string BuildIndexKey(Guid agentId, Guid? conversationId)
        => conversationId is null
            ? $"{KeyPrefix}:{agentId}:__index"
            : $"{KeyPrefix}:{agentId}:{conversationId}:__index";
}
