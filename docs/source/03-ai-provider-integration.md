# AI Provider Integration

*The provider abstraction, the four adapters, resilience and failover, and
offline operation.*

## The contract

Every AI back-end implements `IAIService`:

```csharp
public interface IAIService
{
    string ProviderKey { get; }
    AiProviderKind Kind { get; }
    bool SupportsOfflineOperation { get; }

    Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken ct = default);
    IAsyncEnumerable<AIResponse> StreamAsync(AIRequest request, CancellationToken ct = default);
    Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken ct = default);
    Task<FunctionCallResponse> ExecuteFunctionAsync(FunctionCallRequest request, CancellationToken ct = default);
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
    Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken ct = default);
}
```

Agent code depends on this and never on a vendor SDK, so switching providers is a
configuration change. Decorators implement the same interface, which is why a
caller cannot tell whether it holds a raw adapter or a resilient one.

`AIRequest` and `AIResponse` are provider-neutral. `AIRequest.ComputeCacheKey()`
produces a stable fingerprint of everything that affects the answer — messages,
model, temperature, top-p, max tokens, JSON mode, tool definitions — and
deliberately excludes correlation ids and tenant, which do not change output.

## The four adapters

All derive from `AiProviderBase`, which supplies header construction, timing,
error normalisation and server-sent-event parsing. A subclass only translates
between the neutral model and the vendor's wire format.

### OllamaProvider

Local runtime, typically `http://localhost:11434`. `SupportsOfflineOperation` is
hard-coded true regardless of configuration: the model runs on the same host, so
it keeps answering when the internet is down. This is why the failover chain puts
local providers last — they are the safety net, not the first choice.

Ollama streams newline-delimited JSON rather than SSE frames, so the adapter
reads lines directly instead of using the base class's SSE reader.

### OpenAIProvider

Chat Completions, and by extension any OpenAI-compatible gateway. Every path is
configurable (`ChatPath`, `EmbeddingsPath`, `ModelsPath`, `HealthPath`), so Azure
OpenAI, vLLM, LiteLLM and LocalAI work without new code.

Streaming responses frequently omit usage. The adapter falls back to an estimate
so cost accounting is never silently zero.

### ClaudeProvider

Anthropic Messages API. Two structural differences are handled here:

* the system prompt is a top-level field, not a message;
* consecutive same-role turns are rejected, so `MergeConsecutiveRoles` combines
  them. Tool and function turns are presented as user turns.

Authentication uses `x-api-key` plus `anthropic-version` rather than a bearer
header. There is no embeddings endpoint, so `CreateEmbeddingAsync` returns
`provider.embeddings_unsupported`; the resilient decorator treats that as "not my
job" rather than "provider down" and moves to the next provider.

### CustomHttpProvider

Delegates to the OpenAI adapter but reports `AiProviderKind.Custom` and falls
back to advertising the configured default model when the gateway has no
`/models` endpoint. Use it for anything OpenAI-shaped. For a genuinely different
protocol, derive from `AiProviderBase` instead.

## Resilience: the decorator

`AiProviderFactory.Get()` returns a provider wrapped in `ResilientAiService`,
which adds three behaviours:

1. **Response caching** for repeatable requests.
2. **Failover** to the next provider when one is unreachable.
3. **Durable queueing** when nothing is reachable.

`GetFailoverChain()` returns **raw** adapters, not decorated ones. That is what
prevents infinite recursion: the decorator walks a chain of bare providers rather
than re-entering failover at each hop.

### What counts as a failover-worthy failure

```text
provider.unavailable   provider.timeout   provider.rate_limited   provider.failed
```

Anything else — a content filter, a malformed request — returns immediately,
because another provider would reject it too.

### Caching policy

Only low-temperature, tool-free requests are cached:

```csharp
_options.Cache.Enabled
    && !request.BypassCache
    && request.Temperature <= _options.Cache.MaxTemperatureToCache   // default 0.3
    && request.Functions is null or { Count: 0 }
```

A creative or tool-invoking call is expected to differ between runs, so caching
it would be misleading. Streaming is never cached — a partial stream cannot be
replayed meaningfully.

## Offline operation

### OfflineStateManager

Tracks reachability per provider and rolls it up:

| State | Meaning |
| --- | --- |
| `Online` | at least one non-local provider is reachable |
| `Degraded` | only local providers are reachable |
| `Offline` | nothing is reachable |

Results are cached for fifteen seconds so the request path never pays for a
network probe; `ConnectivityMonitor` refreshes them in the background. A provider
is marked down only after three consecutive failures, so one blip does not take
it out of rotation.

### OfflineQueue

A durable, priority-ordered store backed by **its own SQLite file**. That
separation is deliberate: the queue must survive the main database being
unreachable, which is exactly the situation it exists to handle.

* Priority order: `Critical` → `High` → `Normal` → `Low`, then oldest first.
* Claiming a batch flips rows to `Processing` before returning them, so two
  workers cannot pick up the same item.
* Failures back off exponentially (`2^attempt × 2s`, capped at thirty minutes).
* After `MaxQueueAttempts` a request is dead-lettered.
* Requests past their TTL are dropped rather than replayed.
* `POST /api/v1/system/queue/replay` returns dead-lettered items to the queue.

`OfflineQueueProcessor` drains the queue once connectivity returns, and keeps the
`offline.queue.depth` gauge current.

## Configuration

```json
{
  "AI": {
    "DefaultProvider": "openai",
    "FailoverOrder": [ "openai", "claude", "ollama" ],
    "Providers": {
      "openai": {
        "Kind": "OpenAI",
        "Enabled": true,
        "BaseUrl": "https://api.openai.com",
        "ApiKey": "",
        "DefaultModel": "gpt-4o-mini",
        "EmbeddingModel": "text-embedding-3-small",
        "TimeoutSeconds": 120,
        "MaxRetries": 3,
        "CircuitBreakerThreshold": 5,
        "CircuitBreakerDurationSeconds": 30,
        "PromptCostPer1K": 0.00015,
        "CompletionCostPer1K": 0.0006
      }
    },
    "Cache":   { "Enabled": true, "TtlSeconds": 300, "MaxTemperatureToCache": 0.3 },
    "Offline": { "Enabled": true, "QueueWhenOffline": true, "MaxQueueAttempts": 5 }
  }
}
```

**Never commit an API key.** Supply it through user secrets in development and a
secret store in production:

```bash
dotnet user-secrets set "AI:Providers:openai:ApiKey" "sk-..." --project src/AgentSystem.API
```

Each provider gets its own named `HttpClient` (`ai:{key}`) with an independent
Polly retry and circuit-breaker policy, so one slow vendor cannot exhaust another's
connection pool.

## Customising provider integration

### Adding an OpenAI-compatible gateway

Configuration only — no code:

```json
"providers": {
  "internal-gateway": {
    "Kind": "Custom",
    "Enabled": true,
    "BaseUrl": "https://ai-gateway.internal",
    "DefaultModel": "mixtral-8x7b",
    "ChatPath": "/openai/v1/chat/completions",
    "EmbeddingsPath": "/openai/v1/embeddings",
    "ModelsPath": "/openai/v1/models",
    "HealthPath": "/healthz",
    "Headers": { "X-Gateway-Tenant": "finance" }
  }
}
```

Then point an agent at it by setting its `ProviderKey` to `internal-gateway`.

### Adding a provider with a different protocol

```csharp
public sealed class BedrockProvider : AiProviderBase
{
    public BedrockProvider(string key, ProviderOptions options, HttpClient http,
                           ILogger<BedrockProvider> logger)
        : base(key, options, http, logger) { }

    public override AiProviderKind Kind => AiProviderKind.Custom;

    public override async Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken ct = default)
    {
        // Translate AIRequest → vendor payload, POST, translate back.
        // Use Normalise(ex) for transport failures so the retry middleware
        // recognises the error codes.
    }

    // StreamAsync, CreateEmbeddingAsync, GetAvailableModelsAsync ...
}
```

Then add a case to `AiProviderFactory.Build`. Everything else — caching,
failover, queueing, metrics — applies automatically because the decorator wraps
whatever `Build` returns.

### Changing failover behaviour

`FailoverOrder` sets the sequence. Providers not listed are appended, with local
ones last. To disable failover entirely, list a single provider and set
`AI:Offline:QueueWhenOffline` to `false` so exhaustion surfaces as an error
rather than a queued request.

### Turning off response caching

```json
"AI": { "Cache": { "Enabled": false } }
```

Or per request, set `bypassCache: true` on the execute call.

### Adjusting cost estimates

`PromptCostPer1K` and `CompletionCostPer1K` drive `AIResponse.EstimatedCost`,
which feeds the `ai.cost.estimated` metric and the tenant budget check. Set them
to your negotiated rates; leave them at zero for local models.
