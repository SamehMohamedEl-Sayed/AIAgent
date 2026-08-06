using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Domain.Specifications;
using AgentSystem.SharedKernel.Abstractions;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;
using CacheKeys = AgentSystem.SharedKernel.Constants.CacheKeys;
using AgentSystem.SharedKernel.Paging;
using AgentSystem.SharedKernel.Results;
using AutoMapper;
using MediatR;

namespace AgentSystem.Application.UseCases.Agents;

public sealed record GetAgentQuery(Guid AgentId) : IRequest<Result<AgentDto>>, IAuthorizedRequest, ICacheableQuery
{
    public string RequiredPermission => Perm.ViewAgent;

    public string CacheKey => CacheKeys.Agent(AgentId);

    public TimeSpan? CacheDuration => TimeSpan.FromMinutes(2);
}

public sealed class GetAgentHandler(IAgentRepository agents, IMapper mapper)
    : IRequestHandler<GetAgentQuery, Result<AgentDto>>
{
    public async Task<Result<AgentDto>> Handle(GetAgentQuery request, CancellationToken cancellationToken)
    {
        var agent = await agents.GetWithCapabilitiesAsync(request.AgentId, cancellationToken).ConfigureAwait(false);

        return agent is null
            ? Result.Failure<AgentDto>(Error.NotFound("agent.not_found", $"Agent '{request.AgentId}' was not found."))
            : Result.Success(mapper.Map<AgentDto>(agent));
    }
}

public sealed record ListAgentsQuery : IRequest<Result<PagedResult<AgentSummaryDto>>>, IAuthorizedRequest
{
    public AgentType? Type { get; init; }
    public bool OnlyEnabled { get; init; }
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = PageRequest.DefaultPageSize;

    public string RequiredPermission => Perm.ViewAgent;
}

public sealed class ListAgentsHandler(IAgentRepository agents, ICurrentUser currentUser, IMapper mapper)
    : IRequestHandler<ListAgentsQuery, Result<PagedResult<AgentSummaryDto>>>
{
    public async Task<Result<PagedResult<AgentSummaryDto>>> Handle(ListAgentsQuery request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<PagedResult<AgentSummaryDto>>(
                Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var specification = new AgentsByTenantSpec(tenantId, request.Type, request.OnlyEnabled, request.Search);
        var page = new PageRequest(request.Page, request.PageSize);

        var result = await agents.PageAsync(specification, page, cancellationToken).ConfigureAwait(false);

        return Result.Success(result.Map(mapper.Map<AgentSummaryDto>));
    }
}

public sealed record GetAgentExecutionsQuery(Guid AgentId, int Take = 50) : IRequest<Result<IReadOnlyList<AgentExecutionDto>>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ViewAgent;
}

public sealed class GetAgentExecutionsHandler(IAgentRepository agents, IMapper mapper)
    : IRequestHandler<GetAgentExecutionsQuery, Result<IReadOnlyList<AgentExecutionDto>>>
{
    public async Task<Result<IReadOnlyList<AgentExecutionDto>>> Handle(GetAgentExecutionsQuery request, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(request.Take, 1, 500);
        var executions = await agents.GetRecentExecutionsAsync(request.AgentId, take, cancellationToken).ConfigureAwait(false);

        return Result.Success<IReadOnlyList<AgentExecutionDto>>(
            [.. executions.Select(mapper.Map<AgentExecutionDto>)]);
    }
}

/// <summary>Reports the capabilities the *runtime* actually exposes, which may exceed the stored definition.</summary>
public sealed record GetAgentCapabilitiesQuery(Guid AgentId) : IRequest<Result<IReadOnlyList<AgentCapabilityDto>>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ViewAgent;
}

public sealed class GetAgentCapabilitiesHandler(
    IAgentRepository agents,
    Application.Agents.IAgentFactory factory)
    : IRequestHandler<GetAgentCapabilitiesQuery, Result<IReadOnlyList<AgentCapabilityDto>>>
{
    public async Task<Result<IReadOnlyList<AgentCapabilityDto>>> Handle(GetAgentCapabilitiesQuery request, CancellationToken cancellationToken)
    {
        var definition = await agents.GetWithCapabilitiesAsync(request.AgentId, cancellationToken).ConfigureAwait(false);
        if (definition is null)
        {
            return Result.Failure<IReadOnlyList<AgentCapabilityDto>>(
                Error.NotFound("agent.not_found", $"Agent '{request.AgentId}' was not found."));
        }

        try
        {
            var runtime = factory.Create(definition);

            return Result.Success<IReadOnlyList<AgentCapabilityDto>>(
            [
                .. runtime.Capabilities.Values.Select(c => new AgentCapabilityDto
                {
                    Name = c.Name,
                    Description = c.Description,
                    InputSchema = c.InputSchema,
                    OutputSchema = c.OutputSchema,
                    IsEnabled = true,
                    RequiredPermissions = c.RequiredPermissions
                })
            ]);
        }
        catch (InvalidOperationException ex)
        {
            // No registered implementation - fall back to the stored declaration.
            return Result.Success<IReadOnlyList<AgentCapabilityDto>>(
            [
                .. definition.Capabilities.Select(c => new AgentCapabilityDto
                {
                    Name = c.Name,
                    Description = c.Description ?? ex.Message,
                    InputSchema = c.InputSchema,
                    OutputSchema = c.OutputSchema,
                    IsEnabled = c.IsEnabled,
                    RequiredPermissions = [.. c.RequiredPermissions]
                })
            ]);
        }
    }
}

