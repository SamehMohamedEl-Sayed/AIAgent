using AgentSystem.Domain.Common;
using AgentSystem.Domain.Events;
using AgentSystem.Domain.Exceptions;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Identity;

/// <summary>
/// Aggregate root for a principal. Credentials are stored as a hash produced by
/// the infrastructure layer; the domain never sees a plaintext password.
/// </summary>
public sealed class User : AggregateRoot, ITenantScoped, ISoftDeletable
{
    /// <summary>Failed attempts tolerated before the account locks.</summary>
    public const int MaxFailedAttempts = 5;

    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private readonly List<UserRole> _roles = [];
    private readonly List<string> _directPermissions = [];
    private readonly List<string> _deniedPermissions = [];

    private User()
    {
    }

    public Guid TenantId { get; set; }

    public Email Email { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public string PasswordHash { get; private set; } = null!;

    public PhoneNumber? Phone { get; private set; }

    public bool IsActive { get; private set; }

    public bool EmailConfirmed { get; private set; }

    public bool MfaEnabled { get; private set; }

    /// <summary>Encrypted TOTP shared secret; null when MFA is off.</summary>
    public string? MfaSecret { get; private set; }

    public int FailedAccessCount { get; private set; }

    public DateTimeOffset? LockedOutUntil { get; private set; }

    public DateTimeOffset? LastLoginAt { get; private set; }

    /// <summary>Tokens issued before this instant are rejected - used for global sign-out.</summary>
    public DateTimeOffset? SecurityStampChangedAt { get; private set; }

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public IReadOnlyCollection<UserRole> Roles => _roles.AsReadOnly();

    /// <summary>Permissions granted straight to the user, on top of their roles (ABAC grants).</summary>
    public IReadOnlyCollection<string> DirectPermissions => _directPermissions.AsReadOnly();

    /// <summary>Explicit denials. A denial always beats a grant, from any source.</summary>
    public IReadOnlyCollection<string> DeniedPermissions => _deniedPermissions.AsReadOnly();

    public bool IsLockedOut => LockedOutUntil is not null && LockedOutUntil > DateTimeOffset.UtcNow;

    public static User Register(Guid tenantId, Email email, string displayName, string passwordHash, PhoneNumber? phone = null)
    {
        var user = new User
        {
            TenantId = Guard.AgainstEmpty(tenantId),
            Email = Guard.AgainstNull(email),
            DisplayName = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(displayName), 200).Trim(),
            PasswordHash = Guard.AgainstNullOrWhiteSpace(passwordHash),
            Phone = phone,
            IsActive = true,
            EmailConfirmed = false,
            SecurityStampChangedAt = DateTimeOffset.UtcNow
        };

        user.Raise(new UserRegisteredEvent(user.Id, tenantId, email.Value));
        return user;
    }

    public void AssignRole(Guid roleId, string roleName)
    {
        if (_roles.Any(r => r.RoleId == roleId))
        {
            return;
        }

        _roles.Add(UserRole.Create(Id, roleId));
        Raise(new PermissionChangedEvent(Id, nameof(User), [$"role:{roleName}"], []));
    }

    public void RemoveRole(Guid roleId, string roleName)
    {
        var link = _roles.FirstOrDefault(r => r.RoleId == roleId);
        if (link is null)
        {
            return;
        }

        _roles.Remove(link);
        Raise(new PermissionChangedEvent(Id, nameof(User), [], [$"role:{roleName}"]));
    }

    public void GrantPermission(string permission)
    {
        permission = Guard.AgainstNullOrWhiteSpace(permission).Trim().ToLowerInvariant();
        _deniedPermissions.Remove(permission);

        if (_directPermissions.Contains(permission, StringComparer.Ordinal))
        {
            return;
        }

        _directPermissions.Add(permission);
        Raise(new PermissionChangedEvent(Id, nameof(User), [permission], []));
    }

    public void DenyPermission(string permission)
    {
        permission = Guard.AgainstNullOrWhiteSpace(permission).Trim().ToLowerInvariant();
        _directPermissions.Remove(permission);

        if (_deniedPermissions.Contains(permission, StringComparer.Ordinal))
        {
            return;
        }

        _deniedPermissions.Add(permission);
        Raise(new PermissionChangedEvent(Id, nameof(User), [], [permission]));
    }

    public void ClearPermissionOverride(string permission)
    {
        permission = permission.Trim().ToLowerInvariant();
        _directPermissions.Remove(permission);
        _deniedPermissions.Remove(permission);
    }

    public void ChangePassword(string passwordHash)
    {
        PasswordHash = Guard.AgainstNullOrWhiteSpace(passwordHash);
        SecurityStampChangedAt = DateTimeOffset.UtcNow;
        FailedAccessCount = 0;
        LockedOutUntil = null;
    }

    public void EnableMfa(string encryptedSecret)
    {
        MfaSecret = Guard.AgainstNullOrWhiteSpace(encryptedSecret);
        MfaEnabled = true;
        SecurityStampChangedAt = DateTimeOffset.UtcNow;
    }

    public void DisableMfa()
    {
        MfaEnabled = false;
        MfaSecret = null;
        SecurityStampChangedAt = DateTimeOffset.UtcNow;
    }

    public void ConfirmEmail() => EmailConfirmed = true;

    public void RecordSuccessfulLogin()
    {
        if (!IsActive)
        {
            throw new BusinessRuleViolationException("user.inactive", "The account is deactivated.");
        }

        if (IsLockedOut)
        {
            throw new BusinessRuleViolationException("user.locked_out", $"The account is locked until {LockedOutUntil:u}.");
        }

        LastLoginAt = DateTimeOffset.UtcNow;
        FailedAccessCount = 0;
        LockedOutUntil = null;
        Raise(new UserActivityEvent(Id, "login", null));
    }

    /// <summary>Brute-force protection: locks the account once the threshold is crossed.</summary>
    public void RecordFailedLogin()
    {
        FailedAccessCount++;
        if (FailedAccessCount >= MaxFailedAttempts)
        {
            LockedOutUntil = DateTimeOffset.UtcNow.Add(LockoutDuration);
        }
    }

    public void Unlock()
    {
        FailedAccessCount = 0;
        LockedOutUntil = null;
    }

    public void Deactivate()
    {
        IsActive = false;
        SecurityStampChangedAt = DateTimeOffset.UtcNow;
    }

    public void Activate() => IsActive = true;
}

/// <summary>Join entity between a user and a role.</summary>
public sealed class UserRole : Entity
{
    private UserRole()
    {
    }

    public Guid UserId { get; private set; }
    public Guid RoleId { get; private set; }
    public DateTimeOffset AssignedAt { get; private set; }

    internal static UserRole Create(Guid userId, Guid roleId)
        => new() { UserId = userId, RoleId = roleId, AssignedAt = DateTimeOffset.UtcNow };
}

/// <summary>
/// A named permission bundle. <see cref="ParentRoleName"/> forms the hierarchy;
/// inherited permissions are resolved at evaluation time, not at assignment time.
/// </summary>
public sealed class Role : AggregateRoot, ITenantScoped
{
    private readonly List<string> _permissions = [];

    private Role()
    {
    }

    public Guid TenantId { get; set; }

    public string Name { get; private set; } = null!;

    public string? Description { get; private set; }

    /// <summary>True for the seeded roles; these cannot be deleted.</summary>
    public bool IsSystemRole { get; private set; }

    public string? ParentRoleName { get; private set; }

    public IReadOnlyCollection<string> Permissions => _permissions.AsReadOnly();

    public static Role Create(Guid tenantId, string name, IEnumerable<string> permissions, string? description = null, string? parentRoleName = null, bool isSystemRole = false)
    {
        var role = new Role
        {
            TenantId = Guard.AgainstEmpty(tenantId),
            Name = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(name), 100).Trim(),
            Description = description,
            IsSystemRole = isSystemRole,
            ParentRoleName = parentRoleName
        };

        role._permissions.AddRange(permissions.Select(p => p.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal));
        return role;
    }

    public void Grant(params string[] permissions)
    {
        var added = permissions
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => !_permissions.Contains(p, StringComparer.Ordinal))
            .ToArray();

        if (added.Length == 0)
        {
            return;
        }

        _permissions.AddRange(added);
        Raise(new PermissionChangedEvent(Id, nameof(Role), added, []));
    }

    public void Revoke(params string[] permissions)
    {
        var removed = permissions.Select(p => p.Trim().ToLowerInvariant()).Where(p => _permissions.Remove(p)).ToArray();
        if (removed.Length > 0)
        {
            Raise(new PermissionChangedEvent(Id, nameof(Role), [], removed));
        }
    }

    public void SetParent(string? parentRoleName)
    {
        if (string.Equals(parentRoleName, Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessRuleViolationException("role.self_parent", "A role cannot inherit from itself.");
        }

        ParentRoleName = parentRoleName;
    }

    public void EnsureDeletable()
    {
        if (IsSystemRole)
        {
            throw new BusinessRuleViolationException("role.system_protected", $"The built-in role '{Name}' cannot be deleted.");
        }
    }
}

/// <summary>
/// A non-interactive credential. Only the hash is stored; the plaintext is shown
/// to the operator once at issue time and is unrecoverable afterwards.
/// </summary>
public sealed class ApiKey : AggregateRoot, ITenantScoped
{
    private readonly List<string> _scopes = [];

    private ApiKey()
    {
    }

    public Guid TenantId { get; set; }

    public string Name { get; private set; } = null!;

    /// <summary>Short non-secret prefix used to locate the row before hashing.</summary>
    public string KeyPrefix { get; private set; } = null!;

    public string KeyHash { get; private set; } = null!;

    public Guid? OwnerUserId { get; private set; }

    public DateTimeOffset? ExpiresAt { get; private set; }

    public DateTimeOffset? LastUsedAt { get; private set; }

    public long UsageCount { get; private set; }

    public bool IsRevoked { get; private set; }

    public string? RevocationReason { get; private set; }

    /// <summary>Per-key ceiling; falls back to the tenant default when null.</summary>
    public int? RateLimitPerMinute { get; private set; }

    /// <summary>Identifier of the key this one replaced, so rotations stay traceable.</summary>
    public Guid? RotatedFromId { get; private set; }

    public IReadOnlyCollection<string> Scopes => _scopes.AsReadOnly();

    public bool IsUsable => !IsRevoked && (ExpiresAt is null || ExpiresAt > DateTimeOffset.UtcNow);

    public static ApiKey Issue(
        Guid tenantId,
        string name,
        string keyPrefix,
        string keyHash,
        IEnumerable<string>? scopes = null,
        Guid? ownerUserId = null,
        DateTimeOffset? expiresAt = null,
        int? rateLimitPerMinute = null,
        Guid? rotatedFromId = null)
    {
        var key = new ApiKey
        {
            TenantId = Guard.AgainstEmpty(tenantId),
            Name = Guard.AgainstNullOrWhiteSpace(name).Trim(),
            KeyPrefix = Guard.AgainstNullOrWhiteSpace(keyPrefix),
            KeyHash = Guard.AgainstNullOrWhiteSpace(keyHash),
            OwnerUserId = ownerUserId,
            ExpiresAt = expiresAt,
            RateLimitPerMinute = rateLimitPerMinute,
            RotatedFromId = rotatedFromId
        };

        if (scopes is not null)
        {
            key._scopes.AddRange(scopes.Select(s => s.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal));
        }

        key.Raise(new ApiKeyIssuedEvent(key.Id, tenantId, key.Name, expiresAt));
        return key;
    }

    public void RecordUse()
    {
        UsageCount++;
        LastUsedAt = DateTimeOffset.UtcNow;
    }

    public void Revoke(string reason)
    {
        if (IsRevoked)
        {
            return;
        }

        IsRevoked = true;
        RevocationReason = reason;
        Raise(new ApiKeyRevokedEvent(Id, reason));
    }
}
