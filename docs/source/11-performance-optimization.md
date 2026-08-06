# Performance Optimization

*Caching, database access, and the code-level choices that matter under load.*

## Caching

### The two-tier design

`MultiLevelCacheService` puts a process-local L1 in front of a distributed L2:

* a read checks L1, then L2, back-filling L1 on an L2 hit;
* a write populates both;
* L1 never holds an entry longer than 30 seconds (`MaxLocalLifetime`), however
  long L2 keeps it.

That cap is the point of the design. L1 removes the network round-trip for hot
keys; the short lifetime bounds how stale a local copy can be when another
instance writes.

A cache outage degrades to a miss, never to a request failure — every distributed
operation is wrapped and logged rather than propagated.

### Stampede prevention

When a hot key expires under load, every concurrent request would otherwise call
the origin at once. `GetOrCreateAsync` holds a semaphore per key: the first
caller produces the value, the rest wait and then read it.

```csharp
var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
await gate.WaitAsync(cancellationToken);
try
{
    cached = await GetAsync<T>(key, cancellationToken);   // re-check after waiting
    if (cached is not null) return cached;

    var created = await factory(cancellationToken);
    await SetAsync(key, created, absoluteExpiration, null, cancellationToken);
    return created;
}
finally
{
    gate.Release();
    if (gate.CurrentCount == 1) _locks.TryRemove(key, out _);
}
```

The semaphore is per key, so a miss on one key never blocks another. There is a
test that fires twenty concurrent requests at one key and asserts the factory ran
exactly once.

### What is cached

| Layer | Key | Default TTL |
| --- | --- | --- |
| AI responses | request fingerprint | 300 s |
| Agent executions | tenant + agent + capability + arguments | per capability |
| CQRS queries | `ICacheableQuery.CacheKey` | 300 s |
| Effective permissions | user id | 300 s |
| Provider model catalogue | provider key | 900 s |
| REST resources | resource + id | 60 s |

Agent execution keys are prefixed with the tenant, which both prevents
cross-tenant reads and makes bulk invalidation per tenant possible.

### Invalidation

* **Time-based** — every entry has a TTL.
* **Event-based** — commands evict what they changed. `UpdateAgentHandler` drops
  the agent and the tenant's agent list; permission commands call
  `IPermissionEvaluator.InvalidateAsync`.
* **Prefix-based** — `RemoveByPrefixAsync` clears everything under a prefix.

`RemoveByPrefixAsync` has a documented limit: key tracking is per process, so it
clears the L2 entries this instance knows about plus its own L1, and peers expire
theirs on TTL. For strict cross-instance invalidation, publish an eviction
message on the bus and have each instance clear locally.

## Database

### Indexing

Every index in `EntityConfigurations.cs` exists for a specific query:

| Index | Serves |
| --- | --- |
| `Agents(TenantId, Name)` unique | name-uniqueness check and lookup by name |
| `AgentExecutions(AgentId, StartedAt)` | recent executions without a sort |
| `Documents(TenantId, ContentHash)` | re-upload deduplication |
| `ApiKeys(KeyPrefix)` unique | every API-key authenticated request |
| `WebhookDeliveries(Status, NextAttemptAt)` | the retry sweep |
| `OutboxMessages(ProcessedOn, OccurredOn)` | the relay's only query |
| `SupportTickets(TenantId, Status, Priority)` | the open-ticket queue |

On pgvector: a GIN index for full-text ranking and an HNSW (or IVFFlat) index for
ANN search.

### Avoiding N+1

* `AsSplitQuery()` on multi-collection includes, so several collections do not
  produce a cartesian product.
* `Include` is explicit; lazy loading is not enabled anywhere.
* `AsNoTracking()` on read-only projections, applied automatically by any
  specification that calls `UseNoTracking()`.

### Query shape

`GetRecentExecutionsAsync` queries the execution table directly rather than
loading the agent with its history — an agent may have millions of executions and
loading the aggregate would be catastrophic.

`GetWithMessagesAsync` loads only the trailing N messages via an explicit
collection query, so opening a long conversation stays cheap.

### Paging

`PageAsync` counts against the **unpaged** query and applies paging only to the
data query, so the total reflects everything matching the filter. Page size is
capped at 200 (`PageRequest.MaxPageSize`).

### Bulk operations

`BulkInsertAsync` partitions the input and clears the change tracker between
batches. Without the clear, a 100,000-row import accumulates tracked entities
until the process runs out of memory; with it, memory stays flat.

`BulkDeleteAsync` uses `ExecuteDeleteAsync`, which issues a single SQL statement
instead of loading and deleting each entity.

### Connection management

Pooling is on by default. The SQL Server provider is configured with
`EnableRetryOnFailure(5, 10s)`, so transient faults are retried inside the
provider rather than surfacing to callers.

## Code-level choices

### Async throughout

Every I/O path is async with `ConfigureAwait(false)` in library code. There is no
`.Result` or `.Wait()` anywhere in the request path — one blocking call under
load exhausts the thread pool and takes the whole instance down.

### Bounded parallelism

`ExecuteBatchAsync` uses `Parallel.ForEachAsync` with `MaxDegreeOfParallelism`
(default 4). Unbounded parallelism would exhaust provider rate limits and the
connection pool simultaneously.

### Allocation

* `System.Text.Json` with a single shared `JsonSerializerOptions` instance —
  creating options per call defeats its internal metadata cache and is a common
  hidden cost.
* `ReadOnlySpan<float>` in `CosineSimilarity`, the hottest loop in vector search.
* Collection expressions (`[..]`) and `ToArray()` at boundaries so an
  `IEnumerable` is not enumerated twice.
* Compiled regular expressions via `[GeneratedRegex]`, with explicit timeouts on
  any pattern that touches user input.

### Streaming

`Response.Body.FlushAsync()` after each SSE chunk. Without it the chunks buffer
and the caller sees nothing until the response completes, which defeats
streaming entirely.

## Where time actually goes

For a typical grounded answer:

| Stage | Order of magnitude |
| --- | --- |
| Middleware pipeline | < 1 ms |
| Permission evaluation (cached) | < 1 ms |
| Embedding call | 20–100 ms |
| Vector search (pgvector, top-8) | 5–30 ms |
| Model generation | 500–15,000 ms |
| Persistence | 5–20 ms |

The model call dominates by two orders of magnitude. Optimising the pipeline is
rarely where the win is; **the win is in not calling the model** — response
caching, cacheable capabilities, and a tighter retrieval floor that avoids a
wasted generation.

## Customising for performance

### Enabling Redis

```json
"Infrastructure": { "RedisConnectionString": "redis-master:6379" }
```

Without it, the cache is process-local only — correct for a single instance,
insufficient for several.

### Tuning cache lifetimes

```json
"AI": { "Cache": { "TtlSeconds": 900, "MaxTemperatureToCache": 0.5 } },
"Authorization": { "PermissionCacheSeconds": 600 }
```

Raising `MaxTemperatureToCache` increases hit rate at the cost of answer variety.
Raising `PermissionCacheSeconds` reduces database load but lengthens the window
in which a revoked permission still applies.

### Making a capability cacheable

```csharp
[AgentCapability("Summarise", Cacheable = true, CacheSeconds = 600)]
```

Only do this for deterministic, side-effect-free capabilities. A capability that
writes to the database must never be cached.

### Adjusting L1 lifetime

`MaxLocalLifetime` is a constant on `MultiLevelCacheService`. Raising it improves
hit rate and increases the staleness window across instances; lowering it does
the reverse. Thirty seconds is a deliberate middle ground.

### Adding an index

Add it to the entity configuration and generate a migration:

```csharp
builder.HasIndex(c => new { c.TenantId, c.Status, c.MaturityDate })
    .HasDatabaseName("IX_WakalaContracts_Tenant_Status_Maturity");
```

```bash
./scripts/database/manage-migrations.ps1 -Action add -Name AddContractMaturityIndex
```

### Read replicas

For reporting, register a second context against the replica and resolve it in
query handlers:

```csharp
services.AddDbContext<ReadOnlyDbContext>(o =>
    o.UseSqlServer(configuration.GetConnectionString("ReadReplica"))
     .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
```

Keep commands on the primary. Replication lag means a read immediately after a
write may not see it — route read-your-own-write paths to the primary.
