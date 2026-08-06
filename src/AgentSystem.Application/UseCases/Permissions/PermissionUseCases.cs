using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Results;
using AutoMapper;
using MediatR;

namespace AgentSystem.Application.UseCases.Permissions;

public sealed record AssignRoleCommand(Guid UserId, string RoleName) : IRequest<Result>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => SharedKernel.Constants.Permissions.ManageUsers;
}

public sealed class AssignRoleHandler(
    IUserRepository users,
    IRoleRepository roles,
    IUnitOfWork unitOfWork,
    IPermissionEvaluator evaluator,
    ICurrentUser currentUser)
    : IRequestHandler<AssignRoleCommand, Result>
{
    public async Task<Result> Handle(AssignRoleCommand request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var user = await users.GetWithRolesAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound("user.not_found", $"User '{request.UserId}' was not found."));
        }

        var role = await roles.GetByNameAsync(tenantId, request.RoleName, cancellationToken).ConfigureAwait(false);
        if (role is null)
        {
            return Result.Failure(Error.NotFound("role.not_found", $"Role '{request.RoleName}' was not found."));
        }

        user.AssignRole(role.Id, role.Name);
        users.Update(user);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Effective permissions are cached; drop the entry so the change takes effect immediately.
        await evaluator.InvalidateAsync(user.Id, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }
}

public sealed record RemoveRoleCommand(Guid UserId, string RoleName) : IRequest<Result>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => SharedKernel.Constants.Permissions.ManageUsers;
}

public sealed class RemoveRoleHandler(
    IUserRepository users,
    IRoleRepository roles,
    IUnitOfWork unitOfWork,
    IPermissionEvaluator evaluator,
    ICurrentUser currentUser)
    : IRequestHandler<RemoveRoleCommand, Result>
{
    public async Task<Result> Handle(RemoveRoleCommand request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var user = await users.GetWithRolesAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        var role = await roles.GetByNameAsync(tenantId, request.RoleName, cancellationToken).ConfigureAwait(false);

        if (user is null || role is null)
        {
            return Result.Failure(Error.NotFound("assignment.not_found", "The user or the role was not found."));
        }

        user.RemoveRole(role.Id, role.Name);
        users.Update(user);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await evaluator.InvalidateAsync(user.Id, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }
}

/// <summary>
/// Grants or denies a permission directly on a user, bypassing roles.
/// A denial always wins over any grant, including one inherited from a role.
/// </summary>
public sealed record SetUserPermissionCommand(Guid UserId, string Permission, bool Grant)
    : IRequest<Result>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => SharedKernel.Constants.Permissions.ManageUsers;
}

public sealed class SetUserPermissionHandler(
    IUserRepository users,
    IUnitOfWork unitOfWork,
    IPermissionEvaluator evaluator)
    : IRequestHandler<SetUserPermissionCommand, Result>
{
    public async Task<Result> Handle(SetUserPermissionCommand request, CancellationToken cancellationToken)
    {
        if (!SharedKernel.Constants.Permissions.All.Contains(request.Permission, StringComparer.Ordinal))
        {
            return Result.Failure(Error.Validation("permission.unknown", $"'{request.Permission}' is not a known permission."));
        }

        var user = await users.GetByIdAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound("user.not_found", $"User '{request.UserId}' was not found."));
        }

        if (request.Grant)
        {
            user.GrantPermission(request.Permission);
        }
        else
        {
            user.DenyPermission(request.Permission);
        }

        users.Update(user);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await evaluator.InvalidateAsync(user.Id, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }
}

public sealed record CreateRoleCommand(string Name, string? Description, IReadOnlyList<string> Permissions, string? ParentRoleName)
    : IRequest<Result<RoleDto>>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => SharedKernel.Constants.Permissions.ManageRoles;
}

public sealed class CreateRoleHandler(
    IRoleRepository roles,
    IUnitOfWork unitOfWork,
    ICurrentUser currentUser,
    IMapper mapper)
    : IRequestHandler<CreateRoleCommand, Result<RoleDto>>
{
    public async Task<Result<RoleDto>> Handle(CreateRoleCommand request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<RoleDto>(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var existing = await roles.GetByNameAsync(tenantId, request.Name, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return Result.Failure<RoleDto>(Error.Conflict("role.name_taken", $"A role named '{request.Name}' already exists."));
        }

        var unknown = request.Permissions
            .Where(p => !SharedKernel.Constants.Permissions.All.Contains(p, StringComparer.Ordinal))
            .ToArray();

        if (unknown.Length > 0)
        {
            return Result.Failure<RoleDto>(Error.Validation("permission.unknown", $"Unknown permission(s): {string.Join(", ", unknown)}."));
        }

        var role = Role.Create(tenantId, request.Name, request.Permissions, request.Description, request.ParentRoleName);

        await roles.AddAsync(role, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success(mapper.Map<RoleDto>(role));
    }
}

public sealed record ListRolesQuery : IRequest<Result<IReadOnlyList<RoleDto>>>, IAuthorizedRequest
{
    public string RequiredPermission => SharedKernel.Constants.Permissions.ManageRoles;
}

public sealed class ListRolesHandler(IRoleRepository roles, ICurrentUser currentUser, IMapper mapper)
    : IRequestHandler<ListRolesQuery, Result<IReadOnlyList<RoleDto>>>
{
    public async Task<Result<IReadOnlyList<RoleDto>>> Handle(ListRolesQuery request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<IReadOnlyList<RoleDto>>(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var items = await roles.GetAllForTenantAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return Result.Success<IReadOnlyList<RoleDto>>([.. items.Select(mapper.Map<RoleDto>)]);
    }
}

public sealed record GetEffectivePermissionsQuery(Guid UserId) : IRequest<Result<IReadOnlyCollection<string>>>;

public sealed class GetEffectivePermissionsHandler(IPermissionEvaluator evaluator, ICurrentUser currentUser)
    : IRequestHandler<GetEffectivePermissionsQuery, Result<IReadOnlyCollection<string>>>
{
    public async Task<Result<IReadOnlyCollection<string>>> Handle(GetEffectivePermissionsQuery request, CancellationToken cancellationToken)
    {
        // A caller may always read their own permissions; reading someone else's
        // requires user administration rights.
        if (currentUser.UserId != request.UserId && !currentUser.HasPermission(SharedKernel.Constants.Permissions.ManageUsers))
        {
            return Result.Failure<IReadOnlyCollection<string>>(
                Error.Forbidden("permission.denied", "Reading another user's permissions requires 'admin.users.manage'."));
        }

        var permissions = await evaluator.GetEffectivePermissionsAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        return Result.Success(permissions);
    }
}

/// <summary>Returns every permission the system knows about - used to build admin UIs.</summary>
public sealed record ListAllPermissionsQuery : IRequest<Result<IReadOnlyList<string>>>;

public sealed class ListAllPermissionsHandler : IRequestHandler<ListAllPermissionsQuery, Result<IReadOnlyList<string>>>
{
    public Task<Result<IReadOnlyList<string>>> Handle(ListAllPermissionsQuery request, CancellationToken cancellationToken)
        => Task.FromResult(Result.Success(SharedKernel.Constants.Permissions.All));
}
