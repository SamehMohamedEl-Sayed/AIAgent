using AgentSystem.API.Authentication;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Application.UseCases.Permissions;
using AgentSystem.Domain.Entities.Audit;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Sign-in and token issue.
///
/// Failed attempts are counted on the user aggregate and lock the account after
/// the configured threshold; every outcome is written to the security event log.
/// </summary>
[ApiVersion("1.0")]
[AllowAnonymous]
public sealed class AuthController : ApiControllerBase
{
    private readonly IUserRepository _users;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITokenService _tokens;
    private readonly IPermissionEvaluator _permissions;
    private readonly IAuditService _audit;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        IUserRepository users,
        IUnitOfWork unitOfWork,
        IPasswordHasher passwordHasher,
        ITokenService tokens,
        IPermissionEvaluator permissions,
        IAuditService audit,
        ICurrentUser currentUser,
        ICorrelationContext correlation,
        ILogger<AuthController> logger)
    {
        _users = users;
        _unitOfWork = unitOfWork;
        _passwordHasher = passwordHasher;
        _tokens = tokens;
        _permissions = permissions;
        _audit = audit;
        _currentUser = currentUser;
        _correlation = correlation;
        _logger = logger;
    }

    /// <summary>Exchanges credentials for an access token.</summary>
    [HttpPost("login")]
    [ProducesResponseType(typeof(TokenResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status423Locked)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
    {
        var user = await _users.GetByEmailAsync(request.Email, cancellationToken).ConfigureAwait(false);

        // The same response is returned for an unknown address and a wrong
        // password, so the endpoint cannot be used to enumerate accounts.
        if (user is null || !_passwordHasher.Verify(request.Password, user.PasswordHash))
        {
            if (user is not null)
            {
                user.RecordFailedLogin();
                _users.Update(user);
                await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await RecordAsync("login.failed", false, user?.Id, request.Email, "Invalid credentials.", cancellationToken)
                .ConfigureAwait(false);

            return Unauthorized(new ProblemDetails
            {
                Status = StatusCodes.Status401Unauthorized,
                Title = "Authentication failed.",
                Detail = "The e-mail address or password is incorrect."
            });
        }

        if (user.IsLockedOut)
        {
            await RecordAsync("login.locked", false, user.Id, request.Email, "Account locked.", cancellationToken).ConfigureAwait(false);

            return StatusCode(StatusCodes.Status423Locked, new ProblemDetails
            {
                Status = StatusCodes.Status423Locked,
                Title = "Account locked.",
                Detail = $"Too many failed attempts. Try again after {user.LockedOutUntil:u}."
            });
        }

        if (!user.IsActive)
        {
            await RecordAsync("login.inactive", false, user.Id, request.Email, "Account deactivated.", cancellationToken).ConfigureAwait(false);
            return Unauthorized(new ProblemDetails { Status = StatusCodes.Status401Unauthorized, Title = "The account is deactivated." });
        }

        user.RecordSuccessfulLogin();
        _users.Update(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var roles = await _users.GetRolesForUserAsync(user.Id, cancellationToken).ConfigureAwait(false);
        var permissions = await _permissions.GetEffectivePermissionsAsync(user.Id, cancellationToken).ConfigureAwait(false);

        var pair = _tokens.Issue(user.Id, user.TenantId, user.DisplayName, roles.Select(r => r.Name), permissions);

        await RecordAsync("login.success", true, user.Id, request.Email, null, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("User {UserId} signed in", user.Id);

        return Ok(new TokenResponseDto(pair.Access.Value, pair.RefreshToken, pair.Access.ExpiresAt));
    }

    /// <summary>Returns the calling principal, its roles and its effective permissions.</summary>
    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        if (_currentUser.UserId is not { } userId)
        {
            return Unauthorized();
        }

        var user = await _users.GetWithRolesAsync(userId, cancellationToken).ConfigureAwait(false);

        if (user is null)
        {
            return NotFound();
        }

        var roles = await _users.GetRolesForUserAsync(userId, cancellationToken).ConfigureAwait(false);
        var permissions = await _permissions.GetEffectivePermissionsAsync(userId, cancellationToken).ConfigureAwait(false);

        return Ok(new UserDto
        {
            Id = user.Id,
            TenantId = user.TenantId,
            Email = user.Email.Value,
            DisplayName = user.DisplayName,
            IsActive = user.IsActive,
            EmailConfirmed = user.EmailConfirmed,
            MfaEnabled = user.MfaEnabled,
            IsLockedOut = user.IsLockedOut,
            LastLoginAt = user.LastLoginAt,
            Roles = [.. roles.Select(r => r.Name)],
            Permissions = [.. permissions]
        });
    }

    /// <summary>Changes the caller's own password and invalidates existing sessions.</summary>
    [HttpPost("change-password")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        if (_currentUser.UserId is not { } userId)
        {
            return Unauthorized();
        }

        var user = await _users.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);

        if (user is null || !_passwordHasher.Verify(request.CurrentPassword, user.PasswordHash))
        {
            await RecordAsync("password.change_failed", false, userId, null, "Current password mismatch.", cancellationToken)
                .ConfigureAwait(false);

            return BadRequest(new ProblemDetails { Status = 400, Title = "The current password is incorrect." });
        }

        user.ChangePassword(_passwordHasher.Hash(request.NewPassword));
        _users.Update(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _permissions.InvalidateAsync(userId, cancellationToken).ConfigureAwait(false);

        await RecordAsync("password.changed", true, userId, null, null, cancellationToken).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Effective permissions for a user, after role inheritance and overrides.</summary>
    [HttpGet("permissions/{userId:guid}")]
    [Authorize]
    [ProducesResponseType(typeof(IReadOnlyCollection<string>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Permissions(Guid userId, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new GetEffectivePermissionsQuery(userId), cancellationToken));

    private Task RecordAsync(string eventType, bool succeeded, Guid? userId, string? subject, string? detail, CancellationToken cancellationToken)
        => _audit.RecordAsync(SecurityEvent.Create(
            eventType,
            succeeded,
            userId: userId,
            subject: subject,
            detail: detail,
            ipAddress: _currentUser.IpAddress,
            correlationId: _correlation.CorrelationId,
            severity: succeeded ? "Information" : "Warning"), cancellationToken);
}

public sealed record LoginRequest
{
    public required string Email { get; init; }
    public required string Password { get; init; }
}

public sealed record ChangePasswordRequest
{
    public required string CurrentPassword { get; init; }
    public required string NewPassword { get; init; }
}
