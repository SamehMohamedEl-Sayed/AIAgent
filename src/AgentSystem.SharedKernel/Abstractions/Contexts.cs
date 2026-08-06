namespace AgentSystem.SharedKernel.Abstractions;

/// <summary>Abstracts the clock so time-dependent logic stays testable.</summary>
public interface IDateTimeProvider
{
    DateTimeOffset UtcNow { get; }
    DateOnly Today { get; }
}

public sealed class SystemDateTimeProvider : IDateTimeProvider
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);
}

/// <summary>
/// The caller on whose behalf the current operation runs. Resolved from the
/// JWT / API key by the API layer and consumed by auditing, multi-tenancy
/// filters and the permission evaluator.
/// </summary>
public interface ICurrentUser
{
    Guid? UserId { get; }
    string? UserName { get; }
    Guid? TenantId { get; }
    bool IsAuthenticated { get; }
    IReadOnlyCollection<string> Roles { get; }
    IReadOnlyCollection<string> Permissions { get; }
    string? IpAddress { get; }
    bool HasPermission(string permission);
}

/// <summary>
/// Ambient tenant. <see cref="IsAmbientFilterDisabled"/> lets background jobs and
/// cross-tenant admin queries opt out of the global query filter deliberately.
/// </summary>
public interface ITenantContext
{
    Guid? TenantId { get; }
    string? TenantName { get; }
    bool IsAmbientFilterDisabled { get; }
    IDisposable SuppressTenantFilter();
    void SetTenant(Guid tenantId, string? tenantName = null);
}

/// <summary>Correlation identifier flowing through logs, traces, events and webhooks.</summary>
public interface ICorrelationContext
{
    string CorrelationId { get; }
    string? CausationId { get; }
    void Set(string correlationId, string? causationId = null);
}

public sealed class CorrelationContext : ICorrelationContext
{
    private string _correlationId = Guid.NewGuid().ToString("N");

    public string CorrelationId => _correlationId;

    public string? CausationId { get; private set; }

    public void Set(string correlationId, string? causationId = null)
    {
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            _correlationId = correlationId;
        }

        CausationId = causationId;
    }
}

/// <summary>Symmetric protection for secrets held at rest (API keys, provider tokens).</summary>
public interface ISecretProtector
{
    string Protect(string plainText);
    string Unprotect(string cipherText);
    string Hash(string value);
    bool VerifyHash(string value, string hash);
}
