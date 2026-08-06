using AgentSystem.Domain.Common;

namespace AgentSystem.Domain.Entities.Audit;

/// <summary>
/// Append-only record of a state change: who, what, when, where.
/// Written by the EF <c>AuditInterceptor</c>, never by application code, so it
/// cannot be forgotten at a call site.
/// </summary>
public sealed class AuditEntry : Entity
{
    public Guid? TenantId { get; set; }

    /// <summary>CLR name of the entity that changed.</summary>
    public string EntityName { get; set; } = null!;

    public string EntityId { get; set; } = null!;

    /// <summary><c>Insert</c>, <c>Update</c> or <c>Delete</c>.</summary>
    public string Operation { get; set; } = null!;

    /// <summary>JSON map of changed property to prior value; null on insert.</summary>
    public string? OldValues { get; set; }

    /// <summary>JSON map of changed property to new value; null on delete.</summary>
    public string? NewValues { get; set; }

    /// <summary>Comma-separated names of the properties that actually changed.</summary>
    public string? ChangedColumns { get; set; }

    public Guid? UserId { get; set; }

    public string? UserName { get; set; }

    public string? IpAddress { get; set; }

    public string? UserAgent { get; set; }

    public string? CorrelationId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>
/// Security-relevant events that are not entity mutations: sign-in attempts,
/// permission denials, key use. Kept separate from <see cref="AuditEntry"/> so
/// it can be retained on a different schedule and shipped to a SIEM.
/// </summary>
public sealed class SecurityEvent : Entity
{
    public Guid? TenantId { get; set; }

    /// <summary>e.g. <c>login.success</c>, <c>login.failed</c>, <c>permission.denied</c>, <c>apikey.used</c>.</summary>
    public string EventType { get; set; } = null!;

    /// <summary><c>Information</c>, <c>Warning</c> or <c>Critical</c>.</summary>
    public string Severity { get; set; } = "Information";

    public Guid? UserId { get; set; }

    public string? Subject { get; set; }

    public string? Resource { get; set; }

    public bool Succeeded { get; set; }

    public string? Detail { get; set; }

    public string? IpAddress { get; set; }

    public string? CorrelationId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public static SecurityEvent Create(
        string eventType,
        bool succeeded,
        Guid? tenantId = null,
        Guid? userId = null,
        string? subject = null,
        string? resource = null,
        string? detail = null,
        string? ipAddress = null,
        string? correlationId = null,
        string severity = "Information")
        => new()
        {
            EventType = eventType,
            Succeeded = succeeded,
            TenantId = tenantId,
            UserId = userId,
            Subject = subject,
            Resource = resource,
            Detail = detail,
            IpAddress = ipAddress,
            CorrelationId = correlationId,
            Severity = severity,
            OccurredAt = DateTimeOffset.UtcNow
        };
}
