using System.Security.Claims;
using System.Text.Encodings.Web;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace AgentSystem.API.Authentication;

public sealed class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions
{
    public const string Scheme = "ApiKey";
}

/// <summary>
/// Authenticates machine callers presenting <c>X-Api-Key</c>.
///
/// The resulting principal carries the key's tenant and scopes as permission
/// claims, so an API key can be granted strictly less than the owning user has.
/// </summary>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<ApiKeyAuthenticationOptions>
{
    private readonly IApiKeyManager _apiKeys;
    private readonly IPermissionEvaluator _permissions;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<ApiKeyAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IApiKeyManager apiKeys,
        IPermissionEvaluator permissions)
        : base(options, logger, encoder)
    {
        _apiKeys = apiKeys;
        _permissions = permissions;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HttpHeaders.ApiKey, out var header))
        {
            // Not an API-key request; let another scheme handle it.
            return AuthenticateResult.NoResult();
        }

        var presented = header.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(presented))
        {
            return AuthenticateResult.Fail("The API key header was empty.");
        }

        var apiKey = await _apiKeys.ValidateAsync(presented, Context.RequestAborted).ConfigureAwait(false);

        if (apiKey is null)
        {
            Logger.LogWarning("Rejected an invalid API key from {Ip}", Context.Connection.RemoteIpAddress);
            return AuthenticateResult.Fail("The API key is invalid, expired or revoked.");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, apiKey.OwnerUserId?.ToString() ?? apiKey.Id.ToString()),
            new(ClaimTypes.Name, apiKey.Name),
            new(AppClaimTypes.TenantId, apiKey.TenantId.ToString()),
            new(AppClaimTypes.ApiKeyId, apiKey.Id.ToString())
        };

        // An explicitly scoped key gets exactly those permissions; an unscoped
        // key inherits its owner's effective set.
        if (apiKey.Scopes.Count > 0)
        {
            claims.AddRange(apiKey.Scopes.Select(scope => new Claim(AppClaimTypes.Permission, scope)));
        }
        else if (apiKey.OwnerUserId is { } ownerId)
        {
            var effective = await _permissions.GetEffectivePermissionsAsync(ownerId, Context.RequestAborted).ConfigureAwait(false);
            claims.AddRange(effective.Select(permission => new Claim(AppClaimTypes.Permission, permission)));
        }

        var identity = new ClaimsIdentity(claims, ApiKeyAuthenticationOptions.Scheme);
        var principal = new ClaimsPrincipal(identity);

        return AuthenticateResult.Success(new AuthenticationTicket(principal, ApiKeyAuthenticationOptions.Scheme));
    }
}

/// <summary>Requirement carrying the permission a policy demands.</summary>
public sealed class PermissionRequirement(string permission) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
}

/// <summary>
/// Satisfies a <see cref="PermissionRequirement"/> from the principal's claims,
/// falling back to a database evaluation when the token predates a grant.
/// </summary>
public sealed class PermissionAuthorizationHandler : AuthorizationHandler<PermissionRequirement>
{
    private readonly IPermissionEvaluator _evaluator;
    private readonly ILogger<PermissionAuthorizationHandler> _logger;

    public PermissionAuthorizationHandler(IPermissionEvaluator evaluator, ILogger<PermissionAuthorizationHandler> logger)
    {
        _evaluator = evaluator;
        _logger = logger;
    }

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        var fromClaims = context.User
            .FindAll(AppClaimTypes.Permission)
            .Any(c => string.Equals(c.Value, requirement.Permission, StringComparison.OrdinalIgnoreCase));

        if (fromClaims)
        {
            context.Succeed(requirement);
            return;
        }

        var subject = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                      ?? context.User.FindFirst("sub")?.Value;

        if (!Guid.TryParse(subject, out var userId))
        {
            return;
        }

        // The token may have been issued before the permission was granted.
        if (await _evaluator.HasPermissionAsync(userId, requirement.Permission).ConfigureAwait(false))
        {
            context.Succeed(requirement);
            return;
        }

        _logger.LogInformation("User {UserId} lacks {Permission}", userId, requirement.Permission);
    }
}

/// <summary>
/// Materialises <c>perm:{permission}</c> policies on demand, so every permission
/// constant is usable in <c>[Authorize(Policy = ...)]</c> without registering
/// each one by hand.
/// </summary>
public sealed class PermissionPolicyProvider : Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider
{
    private readonly Microsoft.AspNetCore.Authorization.DefaultAuthorizationPolicyProvider _fallback;

    public PermissionPolicyProvider(IOptions<Microsoft.AspNetCore.Authorization.AuthorizationOptions> options)
        => _fallback = new Microsoft.AspNetCore.Authorization.DefaultAuthorizationPolicyProvider(options);

    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => _fallback.GetDefaultPolicyAsync();

    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => _fallback.GetFallbackPolicyAsync();

    public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (!policyName.StartsWith(Policies.PermissionPolicyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return _fallback.GetPolicyAsync(policyName);
        }

        var permission = policyName[Policies.PermissionPolicyPrefix.Length..];

        var policy = new AuthorizationPolicyBuilder()
            .AddRequirements(new PermissionRequirement(permission))
            .Build();

        return Task.FromResult<AuthorizationPolicy?>(policy);
    }
}

/// <summary>
/// Convenience attribute: <c>[RequiresPermission(Permissions.CreateAgent)]</c>
/// is equivalent to naming the generated policy.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class RequiresPermissionAttribute : AuthorizeAttribute
{
    public RequiresPermissionAttribute(string permission)
        => Policy = $"{Policies.PermissionPolicyPrefix}{permission}";
}
