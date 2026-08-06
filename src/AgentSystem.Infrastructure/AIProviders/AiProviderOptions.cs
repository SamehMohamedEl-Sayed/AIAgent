namespace AgentSystem.Infrastructure.AIProviders;

/// <summary>
/// Root of the <c>AI</c> configuration section. Providers are declared by key,
/// so adding a back-end is a configuration change plus (for a new protocol) one
/// adapter class.
/// </summary>
public sealed class AiOptions
{
    public const string SectionName = "AI";

    /// <summary>Provider used when a request does not name one.</summary>
    public string DefaultProvider { get; set; } = "ollama";

    /// <summary>
    /// Order in which providers are tried when the preferred one is unavailable.
    /// Put a local provider last so it acts as the offline safety net.
    /// </summary>
    public string[] FailoverOrder { get; set; } = [];

    /// <summary>Keyed provider definitions. The key is what agents reference.</summary>
    public Dictionary<string, ProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ResponseCacheOptions Cache { get; set; } = new();

    public OfflineOptions Offline { get; set; } = new();
}

public sealed class ProviderOptions
{
    /// <summary>One of <c>Ollama</c>, <c>OpenAI</c>, <c>Claude</c>, <c>Custom</c>.</summary>
    public string Kind { get; set; } = "Ollama";

    public bool Enabled { get; set; } = true;

    public string BaseUrl { get; set; } = "http://localhost:11434";

    /// <summary>
    /// Read from configuration; supply it through user secrets, an environment
    /// variable or a secret store - never commit it.
    /// </summary>
    public string? ApiKey { get; set; }

    public string DefaultModel { get; set; } = "llama3.1";

    public string? EmbeddingModel { get; set; }

    public int TimeoutSeconds { get; set; } = 120;

    public int MaxRetries { get; set; } = 3;

    /// <summary>Consecutive failures before the provider's circuit opens.</summary>
    public int CircuitBreakerThreshold { get; set; } = 5;

    public int CircuitBreakerDurationSeconds { get; set; } = 30;

    /// <summary>Per-provider ceiling; zero disables the check.</summary>
    public int RateLimitPerMinute { get; set; }

    /// <summary>True for locally hosted runtimes that survive a network outage.</summary>
    public bool IsLocal { get; set; }

    /// <summary>Cost per 1,000 tokens, used for spend estimates and budgets.</summary>
    public decimal PromptCostPer1K { get; set; }

    public decimal CompletionCostPer1K { get; set; }

    /// <summary>Extra headers sent on every request - useful for gateways and proxies.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    /// <summary>API version header value, where the provider requires one.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>
    /// Path overrides for the generic HTTP adapter, so an OpenAI-compatible
    /// gateway can be pointed at without new code.
    /// </summary>
    public string ChatPath { get; set; } = "/v1/chat/completions";

    public string EmbeddingsPath { get; set; } = "/v1/embeddings";

    public string ModelsPath { get; set; } = "/v1/models";

    public string HealthPath { get; set; } = "/v1/models";
}

public sealed class ResponseCacheOptions
{
    public bool Enabled { get; set; } = true;

    public int TtlSeconds { get; set; } = 300;

    /// <summary>
    /// Only deterministic-ish requests are cached; above this temperature the
    /// answer varies enough that a cached reply would be misleading.
    /// </summary>
    public double MaxTemperatureToCache { get; set; } = 0.3d;
}

public sealed class OfflineOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Park requests in the durable queue instead of failing when offline.</summary>
    public bool QueueWhenOffline { get; set; } = true;

    /// <summary>Fall back to a local provider before queueing.</summary>
    public bool FallbackToLocalProvider { get; set; } = true;

    public int HealthCheckIntervalSeconds { get; set; } = 30;

    public int QueueProcessIntervalSeconds { get; set; } = 15;

    public int QueueBatchSize { get; set; } = 25;

    public int MaxQueueAttempts { get; set; } = 5;

    public int QueueTimeToLiveHours { get; set; } = 72;

    /// <summary>SQLite file backing the durable queue.</summary>
    public string QueueConnectionString { get; set; } = "Data Source=offline-queue.db";
}
