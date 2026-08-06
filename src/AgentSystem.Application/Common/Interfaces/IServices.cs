using AgentSystem.Domain.Common;
using AgentSystem.Domain.Entities.Audit;
using AgentSystem.Domain.Enums;

namespace AgentSystem.Application.Common.Interfaces;

/// <summary>
/// Two-tier cache: a process-local L1 in front of a distributed L2. Reads check
/// L1 first; writes populate both. Prefer <see cref="GetOrCreateAsync"/>, which
/// also protects against cache stampede.
/// </summary>
public interface ICacheService
{
    Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default);

    Task SetAsync<T>(string key, T value, TimeSpan? absoluteExpiration = null, TimeSpan? slidingExpiration = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the cached value or produces it exactly once per key. Concurrent
    /// callers for a missing key wait on the first producer instead of all
    /// hitting the origin.
    /// </summary>
    Task<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, TimeSpan? absoluteExpiration = null, CancellationToken cancellationToken = default);

    Task RemoveAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Event-based invalidation: drops every key under a prefix.</summary>
    Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>Marks a query whose result may be cached by the caching pipeline behaviour.</summary>
public interface ICacheableQuery
{
    string CacheKey { get; }

    TimeSpan? CacheDuration { get; }
}

/// <summary>Marks a command that must run inside an explicit transaction.</summary>
public interface ITransactionalCommand;

/// <summary>Declares the permission a request requires; enforced by the authorisation behaviour.</summary>
public interface IAuthorizedRequest
{
    string RequiredPermission { get; }
}

// ---------------------------------------------------------------------------
// Messaging
// ---------------------------------------------------------------------------

public sealed record IntegrationEvent(
    Guid Id,
    string Type,
    string Payload,
    DateTimeOffset OccurredOn,
    Guid? TenantId = null,
    string? CorrelationId = null,
    int SchemaVersion = 1);

/// <summary>
/// Transport-neutral publish/subscribe. The in-memory implementation is the
/// default; RabbitMQ, Azure Service Bus and Kafka adapters implement the same
/// contract, so switching brokers is a configuration change.
/// </summary>
public interface IMessageBus
{
    Task PublishAsync(IntegrationEvent @event, CancellationToken cancellationToken = default);

    Task PublishBatchAsync(IEnumerable<IntegrationEvent> events, CancellationToken cancellationToken = default);

    Task SubscribeAsync(string eventType, Func<IntegrationEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default);

    Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default);
}

/// <summary>Publishes domain events to in-process MediatR handlers after the transaction commits.</summary>
public interface IDomainEventDispatcher
{
    Task DispatchAsync(IEnumerable<IDomainEvent> events, CancellationToken cancellationToken = default);
}

/// <summary>Queues a webhook fan-out for the matching subscriptions.</summary>
public interface IWebhookDispatcher
{
    Task DispatchAsync(string eventType, object payload, Guid? tenantId = null, CancellationToken cancellationToken = default);

    /// <summary>Processes due deliveries, including retries. Driven by a background service.</summary>
    Task<int> ProcessPendingAsync(int maxItems, CancellationToken cancellationToken = default);

    /// <summary>Computes the HMAC-SHA256 signature a receiver should verify.</summary>
    string ComputeSignature(string secret, string payload, long timestamp);
}

// ---------------------------------------------------------------------------
// Security
// ---------------------------------------------------------------------------

/// <summary>
/// Combines RBAC (roles, with inheritance) and ABAC (attribute-driven policy
/// rules). A denial from any source wins over every grant.
/// </summary>
public interface IPermissionEvaluator
{
    Task<bool> HasPermissionAsync(Guid userId, string permission, CancellationToken cancellationToken = default);

    Task<bool> HasAnyPermissionAsync(Guid userId, IEnumerable<string> permissions, CancellationToken cancellationToken = default);

    /// <summary>Effective permissions after role inheritance, direct grants and denials.</summary>
    Task<IReadOnlyCollection<string>> GetEffectivePermissionsAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Evaluates ABAC rules against the supplied attributes.</summary>
    Task<PolicyDecision> EvaluateAsync(PolicyEvaluationContext context, CancellationToken cancellationToken = default);

    Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default);
}

public sealed record PolicyEvaluationContext
{
    public required Guid UserId { get; init; }

    public required string Action { get; init; }

    public string? ResourceType { get; init; }

    public string? ResourceId { get; init; }

    public Guid? TenantId { get; init; }

    /// <summary>Attributes the rules may reference, e.g. <c>contract.amount</c>, <c>time.hour</c>.</summary>
    public IReadOnlyDictionary<string, string?> Attributes { get; init; } = new Dictionary<string, string?>();
}

public sealed record PolicyDecision(PolicyEffect Effect, string? MatchedRule = null, string? Reason = null)
{
    public bool IsAllowed => Effect == PolicyEffect.Allow;

    public static PolicyDecision Allow(string? rule = null) => new(PolicyEffect.Allow, rule);

    public static PolicyDecision Deny(string? rule = null, string? reason = null) => new(PolicyEffect.Deny, rule, reason);
}

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt, string TokenType = "Bearer");

public sealed record TokenPair(AccessToken Access, string RefreshToken, DateTimeOffset RefreshExpiresAt);

public interface ITokenService
{
    TokenPair Issue(Guid userId, Guid tenantId, string userName, IEnumerable<string> roles, IEnumerable<string> permissions);

    /// <summary>Validates signature, lifetime and issuer, returning the principal's id.</summary>
    Task<Guid?> ValidateAsync(string token, CancellationToken cancellationToken = default);

    string HashRefreshToken(string refreshToken);
}

public interface IPasswordHasher
{
    string Hash(string password);

    bool Verify(string password, string hash);

    /// <summary>True when the stored hash used older parameters and should be upgraded on next sign-in.</summary>
    bool NeedsRehash(string hash);
}

public sealed record ApiKeyIssueResult(Guid Id, string PlainTextKey, string Prefix, DateTimeOffset? ExpiresAt);

public interface IApiKeyManager
{
    Task<ApiKeyIssueResult> IssueAsync(Guid tenantId, string name, IEnumerable<string>? scopes = null, Guid? ownerUserId = null, TimeSpan? lifetime = null, CancellationToken cancellationToken = default);

    /// <summary>Resolves a presented key to its record, or null when invalid/revoked/expired.</summary>
    Task<Domain.Entities.Identity.ApiKey?> ValidateAsync(string presentedKey, CancellationToken cancellationToken = default);

    /// <summary>Issues a replacement and revokes the old key after a grace period.</summary>
    Task<ApiKeyIssueResult> RotateAsync(Guid apiKeyId, TimeSpan? overlap = null, CancellationToken cancellationToken = default);

    Task RevokeAsync(Guid apiKeyId, string reason, CancellationToken cancellationToken = default);
}

public sealed record RateLimitResult(bool IsAllowed, int Limit, int Remaining, DateTimeOffset ResetsAt, TimeSpan? RetryAfter = null);

/// <summary>Sliding-window limiter keyed by tenant, user, API key or IP address.</summary>
public interface IRateLimiter
{
    Task<RateLimitResult> AcquireAsync(string scope, string key, int limitPerWindow, TimeSpan window, CancellationToken cancellationToken = default);

    Task ResetAsync(string scope, string key, CancellationToken cancellationToken = default);
}

/// <summary>Writes the security audit trail. Never throws into the caller's path.</summary>
public interface IAuditService
{
    Task RecordAsync(SecurityEvent securityEvent, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEntry>> GetTrailAsync(string entityName, Guid entityId, CancellationToken cancellationToken = default);
}

// ---------------------------------------------------------------------------
// Agent memory
// ---------------------------------------------------------------------------

public sealed record MemoryEntry(
    string Key,
    string Value,
    DateTimeOffset CreatedAt,
    double? Relevance = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// An agent's working memory. Short-term entries are scoped to a conversation
/// and expire; long-term entries are embedded and retrieved by similarity.
/// </summary>
public interface IMemoryStore
{
    Task RememberAsync(Guid agentId, string key, string value, TimeSpan? ttl = null, Guid? conversationId = null, CancellationToken cancellationToken = default);

    Task<string?> RecallAsync(Guid agentId, string key, Guid? conversationId = null, CancellationToken cancellationToken = default);

    /// <summary>Semantic recall over long-term memory.</summary>
    Task<IReadOnlyList<MemoryEntry>> SearchAsync(Guid agentId, string query, int topK = 5, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MemoryEntry>> GetRecentAsync(Guid agentId, int take = 20, Guid? conversationId = null, CancellationToken cancellationToken = default);

    Task ForgetAsync(Guid agentId, string key, Guid? conversationId = null, CancellationToken cancellationToken = default);

    Task ClearAsync(Guid agentId, Guid? conversationId = null, CancellationToken cancellationToken = default);
}

/// <summary>Counts tokens for budgeting and context-window trimming.</summary>
public interface ITokenCounter
{
    int Count(string text, string? model = null);

    int Count(IEnumerable<Models.AIMessage> messages, string? model = null);
}

// ---------------------------------------------------------------------------
// Observability
// ---------------------------------------------------------------------------

/// <summary>Custom metric surface; the implementation writes to an OpenTelemetry meter.</summary>
public interface IAgentMetrics
{
    void RecordExecution(string agentName, string capability, long durationMs, bool succeeded);

    void RecordTokens(string providerKey, string model, int promptTokens, int completionTokens);

    void RecordCost(string providerKey, decimal cost);

    void RecordProviderLatency(string providerKey, long latencyMs, bool succeeded);

    void RecordCacheHit(string cacheName, bool hit);

    void RecordQueueDepth(int depth);

    void RecordRateLimitRejection(string scope);
}

/// <summary>Reports the health of a dependency for the /health endpoints.</summary>
public interface IHealthProbe
{
    string Name { get; }

    Task<(bool Healthy, string? Detail)> CheckAsync(CancellationToken cancellationToken = default);
}
