using System.Text.RegularExpressions;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Constants;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.Security;

/// <summary>
/// Declarative ABAC rule. Rules are supplied through the
/// <c>Authorization:Policies</c> configuration section, so an operator can
/// tighten access without a deployment.
/// </summary>
public sealed class PolicyRule
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Actions this rule applies to. Supports a trailing <c>*</c> wildcard.</summary>
    public string[] Actions { get; set; } = ["*"];

    /// <summary>Resource types this rule applies to; empty means all.</summary>
    public string[] ResourceTypes { get; set; } = [];

    /// <summary>
    /// Attribute conditions, all of which must hold. Each is
    /// <c>attribute op value</c>, e.g. <c>contract.amount gt 1000000</c>.
    /// Operators: eq, ne, gt, ge, lt, le, in, contains, matches.
    /// </summary>
    public string[] Conditions { get; set; } = [];

    /// <summary>Applied when every condition matches.</summary>
    public PolicyEffect Effect { get; set; } = PolicyEffect.Allow;

    /// <summary>Lower numbers are evaluated first.</summary>
    public int Priority { get; set; } = 100;

    public string? Reason { get; set; }
}

public sealed class AuthorizationOptions
{
    public const string SectionName = "Authorization";

    /// <summary>
    /// Evaluated in <see cref="PolicyRule.Priority"/> order; the first match
    /// wins. With no matching rule the request is allowed, because RBAC has
    /// already granted the underlying permission.
    /// </summary>
    public List<PolicyRule> Policies { get; set; } = [];

    /// <summary>How long an effective permission set is cached.</summary>
    public int PermissionCacheSeconds { get; set; } = 300;
}

/// <summary>
/// Combined RBAC + ABAC evaluator.
///
/// Effective permissions are the union of:
/// * permissions on every role held, plus every ancestor role;
/// * direct grants on the user;
/// minus every explicit denial. A denial always wins.
/// </summary>
public sealed class PermissionEvaluator : IPermissionEvaluator
{
    private readonly IUserRepository _users;
    private readonly IRoleRepository _roles;
    private readonly ICacheService _cache;
    private readonly AuthorizationOptions _options;
    private readonly ILogger<PermissionEvaluator> _logger;

    public PermissionEvaluator(
        IUserRepository users,
        IRoleRepository roles,
        ICacheService cache,
        IOptions<AuthorizationOptions> options,
        ILogger<PermissionEvaluator> logger)
    {
        _users = users;
        _roles = roles;
        _cache = cache;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<bool> HasPermissionAsync(Guid userId, string permission, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(userId, cancellationToken).ConfigureAwait(false);
        return effective.Contains(permission, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<bool> HasAnyPermissionAsync(Guid userId, IEnumerable<string> permissions, CancellationToken cancellationToken = default)
    {
        var effective = await GetEffectivePermissionsAsync(userId, cancellationToken).ConfigureAwait(false);
        return permissions.Any(p => effective.Contains(p, StringComparer.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyCollection<string>> GetEffectivePermissionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var cached = await _cache
            .GetOrCreateAsync(
                CacheKeys.UserPermissions(userId),
                token => ResolveAsync(userId, token),
                TimeSpan.FromSeconds(_options.PermissionCacheSeconds),
                cancellationToken)
            .ConfigureAwait(false);

        return cached;
    }

    private async Task<string[]> ResolveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await _users.GetWithRolesAsync(userId, cancellationToken).ConfigureAwait(false);

        if (user is null || !user.IsActive || user.IsLockedOut)
        {
            return [];
        }

        var granted = new HashSet<string>(user.DirectPermissions, StringComparer.OrdinalIgnoreCase);

        var assigned = await _users.GetRolesForUserAsync(userId, cancellationToken).ConfigureAwait(false);
        var tenantRoles = await _roles.GetAllForTenantAsync(user.TenantId, cancellationToken).ConfigureAwait(false);
        var byName = tenantRoles.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var role in assigned)
        {
            foreach (var permission in ExpandRole(role.Name, byName))
            {
                granted.Add(permission);
            }
        }

        // Denials are applied last so they always beat a grant from any source.
        foreach (var denied in user.DeniedPermissions)
        {
            granted.Remove(denied);
        }

        return [.. granted];
    }

    /// <summary>
    /// Walks the role hierarchy, collecting permissions from the role and every
    /// ancestor. Visited names are tracked so a misconfigured cycle terminates
    /// rather than looping forever.
    /// </summary>
    private IEnumerable<string> ExpandRole(string roleName, IReadOnlyDictionary<string, Domain.Entities.Identity.Role> byName)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(roleName);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();

            if (!visited.Add(current))
            {
                continue;
            }

            if (byName.TryGetValue(current, out var role))
            {
                foreach (var permission in role.Permissions)
                {
                    yield return permission;
                }

                if (!string.IsNullOrWhiteSpace(role.ParentRoleName))
                {
                    pending.Enqueue(role.ParentRoleName);
                }
            }
            else if (Roles.DefaultPermissions.TryGetValue(current, out var defaults))
            {
                // Fall back to the built-in bundle when a role has not been seeded.
                foreach (var permission in defaults)
                {
                    yield return permission;
                }
            }

            if (Roles.Hierarchy.TryGetValue(current, out var inherits))
            {
                foreach (var parent in inherits)
                {
                    pending.Enqueue(parent);
                }
            }
        }
    }

    public Task<PolicyDecision> EvaluateAsync(PolicyEvaluationContext context, CancellationToken cancellationToken = default)
    {
        var applicable = _options.Policies
            .Where(p => MatchesAction(p, context.Action) && MatchesResource(p, context.ResourceType))
            .OrderBy(p => p.Priority);

        foreach (var rule in applicable)
        {
            if (!rule.Conditions.All(condition => Evaluate(condition, context)))
            {
                continue;
            }

            if (rule.Effect == PolicyEffect.Deny)
            {
                _logger.LogInformation(
                    "Policy '{Rule}' denied {Action} for user {UserId}", rule.Name, context.Action, context.UserId);
            }

            return Task.FromResult(new PolicyDecision(rule.Effect, rule.Name, rule.Reason));
        }

        // No rule matched. RBAC has already authorised the underlying permission,
        // so the default is allow.
        return Task.FromResult(PolicyDecision.Allow());
    }

    public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default)
        => _cache.RemoveAsync(CacheKeys.UserPermissions(userId), cancellationToken);

    private static bool MatchesAction(PolicyRule rule, string action)
        => rule.Actions.Length == 0 || rule.Actions.Any(pattern =>
            pattern == "*" ||
            (pattern.EndsWith('*') && action.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(pattern, action, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesResource(PolicyRule rule, string? resourceType)
        => rule.ResourceTypes.Length == 0 ||
           (resourceType is not null && rule.ResourceTypes.Contains(resourceType, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Evaluates one <c>attribute op value</c> condition against the context.
    /// An unknown attribute or unparsable operand fails the condition, so a
    /// typo cannot silently widen access.
    /// </summary>
    internal static bool Evaluate(string condition, PolicyEvaluationContext context)
    {
        var parts = condition.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length < 2)
        {
            return false;
        }

        var attribute = parts[0];
        var op = parts[1].ToLowerInvariant();
        var operand = parts.Length > 2 ? parts[2] : string.Empty;

        var actual = attribute switch
        {
            "user.id" => context.UserId.ToString(),
            "tenant.id" => context.TenantId?.ToString(),
            "resource.id" => context.ResourceId,
            "resource.type" => context.ResourceType,
            "action" => context.Action,
            _ => context.Attributes.GetValueOrDefault(attribute)
        };

        if (actual is null)
        {
            return false;
        }

        return op switch
        {
            "eq" => string.Equals(actual, operand, StringComparison.OrdinalIgnoreCase),
            "ne" => !string.Equals(actual, operand, StringComparison.OrdinalIgnoreCase),
            "gt" => CompareNumeric(actual, operand, (a, b) => a > b),
            "ge" => CompareNumeric(actual, operand, (a, b) => a >= b),
            "lt" => CompareNumeric(actual, operand, (a, b) => a < b),
            "le" => CompareNumeric(actual, operand, (a, b) => a <= b),
            "in" => operand.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains(actual, StringComparer.OrdinalIgnoreCase),
            "contains" => actual.Contains(operand, StringComparison.OrdinalIgnoreCase),
            "matches" => SafeRegexMatch(actual, operand),
            _ => false
        };
    }

    private static bool CompareNumeric(string actual, string operand, Func<decimal, decimal, bool> comparer)
        => decimal.TryParse(actual, out var left) && decimal.TryParse(operand, out var right) && comparer(left, right);

    /// <summary>Bounded match time so a pathological pattern cannot hang authorisation.</summary>
    private static bool SafeRegexMatch(string input, string pattern)
    {
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
