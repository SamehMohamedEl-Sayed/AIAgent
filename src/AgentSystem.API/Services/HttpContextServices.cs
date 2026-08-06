using System.Security.Claims;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;

namespace AgentSystem.API.Services;

/// <summary>
/// Reads the authenticated principal from the current HTTP request.
///
/// Permissions come from claims embedded in the token, so an authorisation
/// check costs no database round-trip. Claims are read lazily and cached for
/// the lifetime of the request.
/// </summary>
public sealed class CurrentUser : ICurrentUser
{
    private readonly IHttpContextAccessor _accessor;
    private readonly Lazy<ClaimsPrincipal?> _principal;
    private readonly Lazy<string[]> _roles;
    private readonly Lazy<string[]> _permissions;

    public CurrentUser(IHttpContextAccessor accessor)
    {
        _accessor = accessor;

        _principal = new Lazy<ClaimsPrincipal?>(() => _accessor.HttpContext?.User);

        _roles = new Lazy<string[]>(() =>
            _principal.Value?.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray() ?? []);

        _permissions = new Lazy<string[]>(() =>
            _principal.Value?.FindAll(AppClaimTypes.Permission).Select(c => c.Value).ToArray() ?? []);
    }

    public Guid? UserId
    {
        get
        {
            var raw = _principal.Value?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                      ?? _principal.Value?.FindFirst("sub")?.Value;

            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }

    public string? UserName
        => _principal.Value?.Identity?.Name
           ?? _principal.Value?.FindFirst("unique_name")?.Value;

    public Guid? TenantId
    {
        get
        {
            var raw = _principal.Value?.FindFirst(AppClaimTypes.TenantId)?.Value;
            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }

    public bool IsAuthenticated => _principal.Value?.Identity?.IsAuthenticated ?? false;

    public IReadOnlyCollection<string> Roles => _roles.Value;

    public IReadOnlyCollection<string> Permissions => _permissions.Value;

    /// <summary>Client address, preferring the forwarded header behind a proxy.</summary>
    public string? IpAddress
    {
        get
        {
            var context = _accessor.HttpContext;

            if (context is null)
            {
                return null;
            }

            var forwarded = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();

            return string.IsNullOrWhiteSpace(forwarded)
                ? context.Connection.RemoteIpAddress?.ToString()
                : forwarded.Split(',')[0].Trim();
        }
    }

    public bool HasPermission(string permission)
        => _permissions.Value.Contains(permission, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Ambient tenant for the request, resolved by
/// <see cref="Middleware.TenantResolutionMiddleware"/>.
///
/// <see cref="SuppressTenantFilter"/> exists for the deliberate cross-tenant
/// cases - background jobs and platform administration - and is scoped to a
/// <c>using</c> block so the suppression cannot leak.
/// </summary>
public sealed class TenantContext : ITenantContext
{
    private int _suppressionDepth;

    public Guid? TenantId { get; private set; }

    public string? TenantName { get; private set; }

    public bool IsAmbientFilterDisabled => _suppressionDepth > 0;

    public void SetTenant(Guid tenantId, string? tenantName = null)
    {
        TenantId = tenantId;
        TenantName = tenantName;
    }

    public IDisposable SuppressTenantFilter()
    {
        Interlocked.Increment(ref _suppressionDepth);
        return new Suppression(this);
    }

    private sealed class Suppression : IDisposable
    {
        private readonly TenantContext _owner;
        private bool _disposed;

        public Suppression(TenantContext owner) => _owner = owner;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Interlocked.Decrement(ref _owner._suppressionDepth);
        }
    }
}
