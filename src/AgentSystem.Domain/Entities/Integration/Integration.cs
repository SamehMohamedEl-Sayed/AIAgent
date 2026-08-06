using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Integration;

/// <summary>
/// A caller-registered HTTP endpoint that receives selected system events.
/// The shared secret is stored encrypted and used to sign every delivery.
/// </summary>
public sealed class WebhookSubscription : AggregateRoot, ITenantScoped, ISoftDeletable
{
    private readonly List<string> _eventTypes = [];
    private readonly List<WebhookDelivery> _deliveries = [];

    private WebhookSubscription()
    {
    }

    public Guid TenantId { get; set; }

    public string Name { get; private set; } = null!;

    public string Url { get; private set; } = null!;

    /// <summary>Encrypted HMAC key. Signatures are sent in <c>X-AgentSystem-Signature</c>.</summary>
    public string SecretCipher { get; private set; } = null!;

    public bool IsActive { get; private set; }

    /// <summary>
    /// Optional JSON-path style filter, e.g. <c>agentId=3f2a...</c>. Empty means
    /// "deliver every event of a subscribed type".
    /// </summary>
    public string? Filter { get; private set; }

    public int MaxRetries { get; private set; }

    public int RateLimitPerMinute { get; private set; }

    /// <summary>Consecutive failures. The dispatcher opens its circuit at the configured threshold.</summary>
    public int ConsecutiveFailures { get; private set; }

    public DateTimeOffset? CircuitOpenedAt { get; private set; }

    public DateTimeOffset? LastDeliveryAt { get; private set; }

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public IReadOnlyCollection<string> EventTypes => _eventTypes.AsReadOnly();

    public IReadOnlyList<WebhookDelivery> Deliveries => _deliveries.AsReadOnly();

    /// <summary>Failures tolerated before the endpoint is short-circuited.</summary>
    public const int CircuitBreakThreshold = 10;

    private static readonly TimeSpan CircuitResetAfter = TimeSpan.FromMinutes(5);

    public bool IsCircuitOpen
        => CircuitOpenedAt is not null && CircuitOpenedAt.Value.Add(CircuitResetAfter) > DateTimeOffset.UtcNow;

    public static WebhookSubscription Create(
        Guid tenantId,
        string name,
        string url,
        string secretCipher,
        IEnumerable<string> eventTypes,
        string? filter = null,
        int maxRetries = 5,
        int rateLimitPerMinute = 120)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new Exceptions.DomainValidationException("webhook.url_invalid", "The webhook URL must be an absolute http(s) URL.");
        }

        var subscription = new WebhookSubscription
        {
            TenantId = Guard.AgainstEmpty(tenantId),
            Name = Guard.AgainstNullOrWhiteSpace(name).Trim(),
            Url = url,
            SecretCipher = Guard.AgainstNullOrWhiteSpace(secretCipher),
            IsActive = true,
            Filter = filter,
            MaxRetries = Guard.AgainstOutOfRange(maxRetries, 0, 20),
            RateLimitPerMinute = Guard.AgainstOutOfRange(rateLimitPerMinute, 1, 10_000)
        };

        subscription._eventTypes.AddRange(eventTypes.Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        subscription.Raise(new WebhookSubscriptionChangedEvent(subscription.Id, "created"));
        return subscription;
    }

    public bool Handles(string eventType)
        => IsActive && !IsCircuitOpen &&
           (_eventTypes.Count == 0 ||
            _eventTypes.Contains("*", StringComparer.Ordinal) ||
            _eventTypes.Contains(eventType, StringComparer.OrdinalIgnoreCase));

    public void Subscribe(params string[] eventTypes)
    {
        foreach (var eventType in eventTypes.Select(e => e.Trim()).Where(e => e.Length > 0))
        {
            if (!_eventTypes.Contains(eventType, StringComparer.OrdinalIgnoreCase))
            {
                _eventTypes.Add(eventType);
            }
        }

        Raise(new WebhookSubscriptionChangedEvent(Id, "updated"));
    }

    public void Unsubscribe(params string[] eventTypes)
    {
        foreach (var eventType in eventTypes)
        {
            _eventTypes.RemoveAll(e => string.Equals(e, eventType, StringComparison.OrdinalIgnoreCase));
        }

        Raise(new WebhookSubscriptionChangedEvent(Id, "updated"));
    }

    public WebhookDelivery BeginDelivery(string eventType, Guid eventId, string payload)
    {
        var delivery = WebhookDelivery.Create(Id, eventType, eventId, payload);
        _deliveries.Add(delivery);
        LastDeliveryAt = DateTimeOffset.UtcNow;
        return delivery;
    }

    public void RecordDeliverySuccess()
    {
        ConsecutiveFailures = 0;
        CircuitOpenedAt = null;
    }

    public void RecordDeliveryFailure()
    {
        ConsecutiveFailures++;
        if (ConsecutiveFailures >= CircuitBreakThreshold)
        {
            CircuitOpenedAt = DateTimeOffset.UtcNow;
        }
    }

    public void RotateSecret(string secretCipher)
    {
        SecretCipher = Guard.AgainstNullOrWhiteSpace(secretCipher);
        Raise(new WebhookSubscriptionChangedEvent(Id, "secret_rotated"));
    }

    public void SetActive(bool active)
    {
        IsActive = active;
        if (active)
        {
            ConsecutiveFailures = 0;
            CircuitOpenedAt = null;
        }

        Raise(new WebhookSubscriptionChangedEvent(Id, active ? "enabled" : "disabled"));
    }

    public void UpdateEndpoint(string url, string? filter, int maxRetries, int rateLimitPerMinute)
    {
        Url = Guard.AgainstNullOrWhiteSpace(url);
        Filter = filter;
        MaxRetries = Guard.AgainstOutOfRange(maxRetries, 0, 20);
        RateLimitPerMinute = Guard.AgainstOutOfRange(rateLimitPerMinute, 1, 10_000);
        Raise(new WebhookSubscriptionChangedEvent(Id, "updated"));
    }
}

/// <summary>One attempt (or series of attempts) to push an event to a subscriber.</summary>
public sealed class WebhookDelivery : Entity
{
    private WebhookDelivery()
    {
    }

    public Guid SubscriptionId { get; private set; }

    public string EventType { get; private set; } = null!;

    public Guid EventId { get; private set; }

    public string Payload { get; private set; } = null!;

    public WebhookDeliveryStatus Status { get; private set; }

    public int AttemptCount { get; private set; }

    public int? ResponseStatusCode { get; private set; }

    public string? ResponseBody { get; private set; }

    public string? Error { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>When the next retry becomes eligible (exponential backoff).</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    public long? DurationMs { get; private set; }

    internal static WebhookDelivery Create(Guid subscriptionId, string eventType, Guid eventId, string payload)
        => new()
        {
            SubscriptionId = subscriptionId,
            EventType = eventType,
            EventId = eventId,
            Payload = payload,
            Status = WebhookDeliveryStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow
        };

    public void RecordSuccess(int statusCode, string? body, long durationMs)
    {
        AttemptCount++;
        Status = WebhookDeliveryStatus.Delivered;
        ResponseStatusCode = statusCode;
        ResponseBody = body?.Length > 2000 ? body[..2000] : body;
        DurationMs = durationMs;
        CompletedAt = DateTimeOffset.UtcNow;
        NextAttemptAt = null;
    }

    /// <summary>
    /// Records a failed attempt and schedules the next one with exponential
    /// backoff (2^n seconds, capped at one hour). Gives up past <paramref name="maxRetries"/>.
    /// </summary>
    public void RecordFailure(int? statusCode, string error, long durationMs, int maxRetries)
    {
        AttemptCount++;
        ResponseStatusCode = statusCode;
        Error = error.Length > 1000 ? error[..1000] : error;
        DurationMs = durationMs;

        if (AttemptCount > maxRetries)
        {
            Status = WebhookDeliveryStatus.Abandoned;
            CompletedAt = DateTimeOffset.UtcNow;
            NextAttemptAt = null;
            return;
        }

        Status = WebhookDeliveryStatus.Failed;
        var backoffSeconds = Math.Min(3600, Math.Pow(2, AttemptCount));
        NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(backoffSeconds);
    }

    public bool IsRetryable(DateTimeOffset now)
        => Status is WebhookDeliveryStatus.Pending or WebhookDeliveryStatus.Failed &&
           NextAttemptAt is not null && NextAttemptAt <= now;
}

/// <summary>
/// Transactional outbox row. Domain events are written here inside the same
/// transaction as the state change, then relayed to the bus by a background
/// processor - giving at-least-once delivery without distributed transactions.
/// </summary>
public sealed class OutboxMessage : Entity
{
    private OutboxMessage()
    {
    }

    public string Type { get; private set; } = null!;

    public string Payload { get; private set; } = null!;

    public Guid? TenantId { get; private set; }

    public string? CorrelationId { get; private set; }

    public DateTimeOffset OccurredOn { get; private set; }

    public DateTimeOffset? ProcessedOn { get; private set; }

    public int AttemptCount { get; private set; }

    public string? Error { get; private set; }

    /// <summary>Schema version, so consumers can migrate event shapes safely.</summary>
    public int SchemaVersion { get; private set; }

    public static OutboxMessage From(string type, string payload, Guid? tenantId, string? correlationId, DateTimeOffset occurredOn, int schemaVersion = 1)
        => new()
        {
            Type = Guard.AgainstNullOrWhiteSpace(type),
            Payload = Guard.AgainstNullOrWhiteSpace(payload),
            TenantId = tenantId,
            CorrelationId = correlationId,
            OccurredOn = occurredOn,
            SchemaVersion = schemaVersion
        };

    public void MarkProcessed()
    {
        ProcessedOn = DateTimeOffset.UtcNow;
        Error = null;
    }

    public void MarkFailed(string error)
    {
        AttemptCount++;
        Error = error.Length > 2000 ? error[..2000] : error;
    }
}

/// <summary>
/// An AI request parked while the system is offline or a provider is unreachable.
/// Persisted to a local SQLite store so the queue survives a restart.
/// </summary>
public sealed class QueuedAiRequest : Entity
{
    private QueuedAiRequest()
    {
    }

    public Guid? TenantId { get; private set; }

    public Guid? AgentId { get; private set; }

    public string ProviderKey { get; private set; } = null!;

    public string PayloadJson { get; private set; } = null!;

    public RequestPriority Priority { get; private set; }

    public QueuedRequestStatus Status { get; private set; }

    public int AttemptCount { get; private set; }

    public int MaxAttempts { get; private set; }

    public string? LastError { get; private set; }

    public string? ResultJson { get; private set; }

    public string? CorrelationId { get; private set; }

    public DateTimeOffset EnqueuedAt { get; private set; }

    public DateTimeOffset? NextAttemptAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Requests older than this are dropped rather than replayed.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    public bool IsExpired(DateTimeOffset now) => ExpiresAt is not null && ExpiresAt <= now;

    public static QueuedAiRequest Enqueue(
        string providerKey,
        string payloadJson,
        RequestPriority priority = RequestPriority.Normal,
        Guid? tenantId = null,
        Guid? agentId = null,
        string? correlationId = null,
        int maxAttempts = 5,
        TimeSpan? timeToLive = null)
        => new()
        {
            ProviderKey = Guard.AgainstNullOrWhiteSpace(providerKey),
            PayloadJson = Guard.AgainstNullOrWhiteSpace(payloadJson),
            Priority = priority,
            Status = QueuedRequestStatus.Pending,
            TenantId = tenantId,
            AgentId = agentId,
            CorrelationId = correlationId,
            MaxAttempts = Guard.AgainstOutOfRange(maxAttempts, 1, 50),
            EnqueuedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = DateTimeOffset.UtcNow,
            ExpiresAt = timeToLive is null ? null : DateTimeOffset.UtcNow.Add(timeToLive.Value)
        };

    public void BeginProcessing()
    {
        Status = QueuedRequestStatus.Processing;
        AttemptCount++;
    }

    public void Complete(string resultJson)
    {
        Status = QueuedRequestStatus.Completed;
        ResultJson = resultJson;
        CompletedAt = DateTimeOffset.UtcNow;
        NextAttemptAt = null;
        LastError = null;
    }

    /// <summary>Schedules a retry, or moves the request to the dead-letter state.</summary>
    public void Fail(string error)
    {
        LastError = error.Length > 2000 ? error[..2000] : error;

        if (AttemptCount >= MaxAttempts)
        {
            Status = QueuedRequestStatus.DeadLettered;
            CompletedAt = DateTimeOffset.UtcNow;
            NextAttemptAt = null;
            return;
        }

        Status = QueuedRequestStatus.Failed;
        var backoffSeconds = Math.Min(1800, Math.Pow(2, AttemptCount) * 2);
        NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(backoffSeconds);
    }

    public void DeadLetter(string reason)
    {
        Status = QueuedRequestStatus.DeadLettered;
        LastError = reason;
        CompletedAt = DateTimeOffset.UtcNow;
        NextAttemptAt = null;
    }

    /// <summary>Returns a dead-lettered request to the pending queue with a fresh attempt budget.</summary>
    public void Requeue()
    {
        Status = QueuedRequestStatus.Pending;
        AttemptCount = 0;
        NextAttemptAt = DateTimeOffset.UtcNow;
        CompletedAt = null;
        LastError = null;
    }
}
