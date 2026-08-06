using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Services.Cache;

/// <summary>
/// Two-tier cache: an in-process L1 in front of a distributed L2 (Redis).
///
/// * Reads check L1, then L2, back-filling L1 on an L2 hit.
/// * Writes populate both, with L1 given the shorter of the two lifetimes so a
///   stale local copy cannot outlive the shared one.
/// * <see cref="GetOrCreateAsync"/> serialises concurrent misses per key, which
///   is what prevents a cache stampede on an expensive origin call.
/// </summary>
public sealed class MultiLevelCacheService : ICacheService
{
    /// <summary>L1 never holds an entry longer than this, however long L2 keeps it.</summary>
    private static readonly TimeSpan MaxLocalLifetime = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

    private readonly IMemoryCache _local;
    private readonly IDistributedCache? _distributed;
    private readonly ILogger<MultiLevelCacheService> _logger;

    /// <summary>One semaphore per key, so a miss blocks only callers wanting the same value.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>Tracks live keys so prefix invalidation can work without Redis SCAN.</summary>
    private readonly ConcurrentDictionary<string, byte> _knownKeys = new(StringComparer.Ordinal);

    public MultiLevelCacheService(IMemoryCache local, ILogger<MultiLevelCacheService> logger, IDistributedCache? distributed = null)
    {
        _local = local;
        _logger = logger;
        _distributed = distributed;
    }

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        if (_local.TryGetValue(key, out var local) && local is T typed)
        {
            return typed;
        }

        if (_distributed is null)
        {
            return default;
        }

        try
        {
            var payload = await _distributed.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (payload is null or { Length: 0 })
            {
                return default;
            }

            var value = JsonSerializer.Deserialize<T>(Encoding.UTF8.GetString(payload), JsonDefaults.Options);

            if (value is not null)
            {
                // Back-fill L1 briefly so a hot key stops crossing the network.
                _local.Set(key, value, MaxLocalLifetime);
                _knownKeys.TryAdd(key, 0);
            }

            return value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A cache outage must degrade to a miss, never to a request failure.
            _logger.LogWarning(ex, "Distributed cache read failed for {Key}; treating as a miss", key);
            return default;
        }
    }

    public async Task SetAsync<T>(
        string key,
        T value,
        TimeSpan? absoluteExpiration = null,
        TimeSpan? slidingExpiration = null,
        CancellationToken cancellationToken = default)
    {
        if (value is null)
        {
            return;
        }

        var lifetime = absoluteExpiration ?? DefaultLifetime;

        _local.Set(key, value, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = lifetime < MaxLocalLifetime ? lifetime : MaxLocalLifetime,
            SlidingExpiration = slidingExpiration,
            Size = 1
        });

        _knownKeys.TryAdd(key, 0);

        if (_distributed is null)
        {
            return;
        }

        try
        {
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonDefaults.Options));

            await _distributed.SetAsync(key, payload, new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = lifetime,
                SlidingExpiration = slidingExpiration
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Distributed cache write failed for {Key}", key);
        }
    }

    public async Task<T> GetOrCreateAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? absoluteExpiration = null,
        CancellationToken cancellationToken = default)
    {
        var cached = await GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return cached;
        }

        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Re-check: another caller may have populated the entry while we waited.
            cached = await GetAsync<T>(key, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                return cached;
            }

            var created = await factory(cancellationToken).ConfigureAwait(false);

            if (created is not null)
            {
                await SetAsync(key, created, absoluteExpiration, null, cancellationToken).ConfigureAwait(false);
            }

            return created;
        }
        finally
        {
            gate.Release();

            // Drop the semaphore once nobody is queued behind it.
            if (gate.CurrentCount == 1)
            {
                _locks.TryRemove(key, out _);
            }
        }
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _local.Remove(key);
        _knownKeys.TryRemove(key, out _);

        if (_distributed is null)
        {
            return;
        }

        try
        {
            await _distributed.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Distributed cache eviction failed for {Key}", key);
        }
    }

    /// <summary>
    /// Evicts every tracked key under a prefix. Tracking is per process, so in a
    /// multi-instance deployment this clears the shared L2 entries this instance
    /// knows about plus its own L1; peers expire theirs on TTL. For strict
    /// cross-instance invalidation, publish an eviction message on the bus.
    /// </summary>
    public async Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var matches = _knownKeys.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

        foreach (var key in matches)
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogDebug("Evicted {Count} cache entries under prefix {Prefix}", matches.Length, prefix);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        if (_local.TryGetValue(key, out _))
        {
            return true;
        }

        if (_distributed is null)
        {
            return false;
        }

        try
        {
            var payload = await _distributed.GetAsync(key, cancellationToken).ConfigureAwait(false);
            return payload is { Length: > 0 };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Distributed cache existence check failed for {Key}", key);
            return false;
        }
    }
}
