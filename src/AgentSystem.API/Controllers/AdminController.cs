using AgentSystem.API.Authentication;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Application.UseCases.Permissions;
using AgentSystem.SharedKernel.Abstractions;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Tenant administration: roles, permission grants and API keys.
///
/// Every endpoint here is guarded by an administration permission, and each
/// change invalidates the affected user's cached permission set so it takes
/// effect on the next request rather than on token expiry.
/// </summary>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin")]
public sealed class AdminController : ApiControllerBase
{
    private readonly IApiKeyManager _apiKeys;
    private readonly ILogger<AdminController> _logger;

    public AdminController(IApiKeyManager apiKeys, ILogger<AdminController> logger)
    {
        _apiKeys = apiKeys;
        _logger = logger;
    }

    // -----------------------------------------------------------------------
    // Roles and permissions
    // -----------------------------------------------------------------------

    /// <summary>Every permission the system recognises - use it to build an admin UI.</summary>
    [HttpGet("permissions")]
    [RequiresPermission(Perm.ManageRoles)]
    [ProducesResponseType(typeof(IReadOnlyList<string>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPermissions(CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ListAllPermissionsQuery(), cancellationToken));

    /// <summary>Lists the roles defined for the caller's tenant.</summary>
    [HttpGet("roles")]
    [RequiresPermission(Perm.ManageRoles)]
    [ProducesResponseType(typeof(IReadOnlyList<RoleDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ListRoles(CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ListRolesQuery(), cancellationToken));

    /// <summary>
    /// Creates a custom role. Setting <c>parentRoleName</c> makes it inherit the
    /// parent's permissions, resolved at evaluation time rather than copied.
    /// </summary>
    [HttpPost("roles")]
    [RequiresPermission(Perm.ManageRoles)]
    [ProducesResponseType(typeof(RoleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(
            new CreateRoleCommand(request.Name, request.Description, request.Permissions, request.ParentRoleName),
            cancellationToken));

    /// <summary>Assigns a role to a user.</summary>
    [HttpPost("users/{userId:guid}/roles/{roleName}")]
    [RequiresPermission(Perm.ManageUsers)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> AssignRole(Guid userId, string roleName, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new AssignRoleCommand(userId, roleName), cancellationToken));

    /// <summary>Removes a role from a user.</summary>
    [HttpDelete("users/{userId:guid}/roles/{roleName}")]
    [RequiresPermission(Perm.ManageUsers)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RemoveRole(Guid userId, string roleName, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new RemoveRoleCommand(userId, roleName), cancellationToken));

    /// <summary>
    /// Grants or denies a permission directly on a user, overriding their roles.
    /// A denial always beats a grant from any source.
    /// </summary>
    [HttpPut("users/{userId:guid}/permissions/{permission}")]
    [RequiresPermission(Perm.ManageUsers)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetPermission(Guid userId, string permission, [FromQuery] bool grant = true, CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new SetUserPermissionCommand(userId, permission, grant), cancellationToken));

    // -----------------------------------------------------------------------
    // API keys
    // -----------------------------------------------------------------------

    /// <summary>
    /// Issues an API key. The plaintext is returned exactly once - it is stored
    /// only as a hash and cannot be recovered afterwards.
    /// </summary>
    [HttpPost("api-keys")]
    [RequiresPermission(Perm.ManageApiKeys)]
    [ProducesResponseType(typeof(ApiKeyIssueResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> IssueApiKey(
        [FromBody] IssueApiKeyRequest request,
        [FromServices] ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "The request does not carry a tenant context." });
        }

        var result = await _apiKeys.IssueAsync(
            tenantId,
            request.Name,
            request.Scopes,
            request.OwnerUserId ?? currentUser.UserId,
            request.LifetimeDays is { } days ? TimeSpan.FromDays(days) : null,
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("API key {ApiKeyId} issued by {UserId}", result.Id, currentUser.UserId);

        return Ok(result);
    }

    /// <summary>
    /// Issues a replacement key. The previous key keeps working for the
    /// configured overlap window so callers can migrate without an outage.
    /// </summary>
    [HttpPost("api-keys/{apiKeyId:guid}/rotate")]
    [RequiresPermission(Perm.ManageApiKeys)]
    [ProducesResponseType(typeof(ApiKeyIssueResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> RotateApiKey(Guid apiKeyId, CancellationToken cancellationToken)
        => Ok(await _apiKeys.RotateAsync(apiKeyId, null, cancellationToken).ConfigureAwait(false));

    /// <summary>Revokes a key immediately.</summary>
    [HttpDelete("api-keys/{apiKeyId:guid}")]
    [RequiresPermission(Perm.ManageApiKeys)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RevokeApiKey(Guid apiKeyId, [FromQuery] string reason = "Revoked by an administrator.", CancellationToken cancellationToken = default)
    {
        await _apiKeys.RevokeAsync(apiKeyId, reason, cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}

public sealed record CreateRoleRequest
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>Optional parent whose permissions this role inherits.</summary>
    public string? ParentRoleName { get; init; }
}

public sealed record IssueApiKeyRequest
{
    public required string Name { get; init; }

    /// <summary>Leave empty to inherit the owner's effective permissions.</summary>
    public IReadOnlyList<string>? Scopes { get; init; }

    public Guid? OwnerUserId { get; init; }

    /// <summary>Null issues a non-expiring key.</summary>
    public int? LifetimeDays { get; init; }
}
