using AgentSystem.Application.Agents;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Abstractions;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;
using CacheKeys = AgentSystem.SharedKernel.Constants.CacheKeys;
using AgentSystem.SharedKernel.Results;
using AutoMapper;
using MediatR;

namespace AgentSystem.Application.UseCases.Agents;

// ---------------------------------------------------------------------------
// CreateAgent
// ---------------------------------------------------------------------------

public sealed record CreateAgentCommand : IRequest<Result<AgentDto>>, ITransactionalCommand, IAuthorizedRequest
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public AgentType Type { get; init; } = AgentType.Custom;
    public string ProviderKey { get; init; } = "ollama";
    public string Model { get; init; } = "llama3.1";
    public double Temperature { get; init; } = 0.2d;
    public int MaxTokens { get; init; } = 2048;
    public int TimeoutSeconds { get; init; } = 120;
    public int MaxRetries { get; init; } = 3;
    public bool StreamingEnabled { get; init; } = true;
    public bool MemoryEnabled { get; init; } = true;
    public int MemoryWindow { get; init; } = 20;
    public string? SystemPrompt { get; init; }

    /// <summary>Required when <see cref="Type"/> is <see cref="AgentType.Custom"/>.</summary>
    public string? ImplementationType { get; init; }

    public IReadOnlyList<string>? RequiredPermissions { get; init; }

    /// <summary>Extra configuration keys, including declarative capabilities for generic agents.</summary>
    public Dictionary<string, object?>? Extra { get; init; }

    public IReadOnlyList<CapabilityInput>? Capabilities { get; init; }

    public IReadOnlyList<DataSourceInput>? DataSources { get; init; }

    public string RequiredPermission => Perm.CreateAgent;
}

public sealed record CapabilityInput(string Name, string? Description, string InputSchema = "{}", string? OutputSchema = null, string[]? RequiredPermissions = null);

public sealed record DataSourceInput(string Key, string Kind, string ConnectionRef, bool IsReadOnly = true);

public sealed class CreateAgentHandler(
    IAgentRepository agents,
    IUnitOfWork unitOfWork,
    ICurrentUser currentUser,
    ICacheService cache,
    IMapper mapper)
    : IRequestHandler<CreateAgentCommand, Result<AgentDto>>
{
    public async Task<Result<AgentDto>> Handle(CreateAgentCommand request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<AgentDto>(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var existing = await agents.GetByNameAsync(tenantId, request.Name, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return Result.Failure<AgentDto>(Error.Conflict("agent.name_taken", $"An agent named '{request.Name}' already exists."));
        }

        Agent agent;
        try
        {
            var configuration = AgentConfiguration.Create(
                request.ProviderKey,
                request.Model,
                request.Temperature,
                request.MaxTokens,
                request.TimeoutSeconds,
                request.MaxRetries,
                request.StreamingEnabled,
                request.MemoryEnabled,
                request.MemoryWindow,
                request.SystemPrompt,
                request.Extra);

            agent = Agent.Create(
                tenantId,
                request.Name,
                request.Type,
                configuration,
                request.Description,
                request.ImplementationType,
                request.RequiredPermissions);

            foreach (var capability in request.Capabilities ?? [])
            {
                agent.AddCapability(
                    capability.Name,
                    capability.Description,
                    capability.InputSchema,
                    capability.OutputSchema,
                    capability.RequiredPermissions);
            }

            foreach (var source in request.DataSources ?? [])
            {
                agent.AttachDataSource(source.Key, source.Kind, source.ConnectionRef, source.IsReadOnly);
            }
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            return Result.Failure<AgentDto>(Error.Validation(ex.Code, ex.Message));
        }

        await agents.AddAsync(agent, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await cache.RemoveAsync(CacheKeys.AgentList(tenantId), cancellationToken).ConfigureAwait(false);

        return Result.Success(mapper.Map<AgentDto>(agent));
    }
}

// ---------------------------------------------------------------------------
// UpdateAgent
// ---------------------------------------------------------------------------

public sealed record UpdateAgentCommand : IRequest<Result<AgentDto>>, ITransactionalCommand, IAuthorizedRequest
{
    public required Guid AgentId { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? ProviderKey { get; init; }
    public string? Model { get; init; }
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public int? TimeoutSeconds { get; init; }
    public int? MaxRetries { get; init; }
    public bool? StreamingEnabled { get; init; }
    public bool? MemoryEnabled { get; init; }
    public int? MemoryWindow { get; init; }
    public string? SystemPrompt { get; init; }
    public bool? IsEnabled { get; init; }
    public Dictionary<string, object?>? Extra { get; init; }

    public string RequiredPermission => Perm.UpdateAgent;
}

public sealed class UpdateAgentHandler(
    IAgentRepository agents,
    IUnitOfWork unitOfWork,
    ICacheService cache,
    IMapper mapper)
    : IRequestHandler<UpdateAgentCommand, Result<AgentDto>>
{
    public async Task<Result<AgentDto>> Handle(UpdateAgentCommand request, CancellationToken cancellationToken)
    {
        var agent = await agents.GetWithCapabilitiesAsync(request.AgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return Result.Failure<AgentDto>(Error.NotFound("agent.not_found", $"Agent '{request.AgentId}' was not found."));
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                agent.Rename(request.Name);
            }

            if (request.Description is not null)
            {
                agent.Describe(request.Description);
            }

            var configuration = agent.Configuration.With(
                request.ProviderKey,
                request.Model,
                request.Temperature,
                request.MaxTokens,
                request.TimeoutSeconds,
                request.MaxRetries,
                request.StreamingEnabled,
                request.MemoryEnabled,
                request.MemoryWindow,
                request.SystemPrompt,
                request.Extra);

            agent.Reconfigure(configuration);

            if (request.IsEnabled is { } enabled)
            {
                if (enabled)
                {
                    agent.Enable();
                }
                else
                {
                    agent.Disable();
                }
            }
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            return Result.Failure<AgentDto>(Error.Validation(ex.Code, ex.Message));
        }

        agents.Update(agent);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await cache.RemoveAsync(CacheKeys.Agent(agent.Id), cancellationToken).ConfigureAwait(false);
        await cache.RemoveAsync(CacheKeys.AgentList(agent.TenantId), cancellationToken).ConfigureAwait(false);

        return Result.Success(mapper.Map<AgentDto>(agent));
    }
}

// ---------------------------------------------------------------------------
// DeleteAgent (soft delete)
// ---------------------------------------------------------------------------

public sealed record DeleteAgentCommand(Guid AgentId) : IRequest<Result>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => Perm.DeleteAgent;
}

public sealed class DeleteAgentHandler(
    IAgentRepository agents,
    IUnitOfWork unitOfWork,
    IAgentRegistry registry,
    ICurrentUser currentUser,
    ICacheService cache)
    : IRequestHandler<DeleteAgentCommand, Result>
{
    public async Task<Result> Handle(DeleteAgentCommand request, CancellationToken cancellationToken)
    {
        var agent = await agents.GetByIdAsync(request.AgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return Result.Failure(Error.NotFound("agent.not_found", $"Agent '{request.AgentId}' was not found."));
        }

        agent.MarkDeleted(currentUser.UserId);
        agents.Update(agent);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        registry.UnregisterAgent(agent.Id);
        await cache.RemoveAsync(CacheKeys.Agent(agent.Id), cancellationToken).ConfigureAwait(false);
        await cache.RemoveAsync(CacheKeys.AgentList(agent.TenantId), cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }
}

// ---------------------------------------------------------------------------
// ExecuteAgent
// ---------------------------------------------------------------------------

public sealed record ExecuteAgentCommand : IRequest<Result<ExecutionResultDto>>, IAuthorizedRequest
{
    public required Guid AgentId { get; init; }
    public required string Capability { get; init; }
    public string ArgumentsJson { get; init; } = "{}";
    public string? Prompt { get; init; }
    public Guid? ConversationId { get; init; }
    public bool BypassCache { get; init; }
    public int? TimeoutSecondsOverride { get; init; }

    public string RequiredPermission => Perm.ExecuteAgent;
}

public sealed class ExecuteAgentHandler(IAgentRuntime runtime, IMapper mapper)
    : IRequestHandler<ExecuteAgentCommand, Result<ExecutionResultDto>>
{
    public async Task<Result<ExecutionResultDto>> Handle(ExecuteAgentCommand request, CancellationToken cancellationToken)
    {
        var outcome = await runtime.ExecuteAsync(new AgentExecutionRequest
        {
            AgentId = request.AgentId,
            Capability = request.Capability,
            ArgumentsJson = request.ArgumentsJson,
            Prompt = request.Prompt,
            ConversationId = request.ConversationId,
            BypassCache = request.BypassCache,
            TimeoutSecondsOverride = request.TimeoutSecondsOverride
        }, cancellationToken).ConfigureAwait(false);

        return outcome.IsSuccess
            ? Result.Success(mapper.Map<ExecutionResultDto>(outcome.Value))
            : Result.Failure<ExecutionResultDto>(outcome.Error);
    }
}

// ---------------------------------------------------------------------------
// Batch execution
// ---------------------------------------------------------------------------

public sealed record ExecuteAgentBatchCommand : IRequest<Result<IReadOnlyList<ExecutionResultDto>>>, IAuthorizedRequest
{
    public required Guid AgentId { get; init; }
    public required string Capability { get; init; }
    public required IReadOnlyList<string> ArgumentSets { get; init; }
    public int MaxDegreeOfParallelism { get; init; } = 4;

    public string RequiredPermission => Perm.ExecuteAgent;
}

public sealed class ExecuteAgentBatchHandler(IAgentRuntime runtime, IMapper mapper)
    : IRequestHandler<ExecuteAgentBatchCommand, Result<IReadOnlyList<ExecutionResultDto>>>
{
    /// <summary>Guards against a single call fanning out into an unbounded workload.</summary>
    public const int MaxBatchSize = 500;

    public async Task<Result<IReadOnlyList<ExecutionResultDto>>> Handle(ExecuteAgentBatchCommand request, CancellationToken cancellationToken)
    {
        if (request.ArgumentSets.Count == 0)
        {
            return Result.Failure<IReadOnlyList<ExecutionResultDto>>(
                Error.Validation("batch.empty", "At least one argument set is required."));
        }

        if (request.ArgumentSets.Count > MaxBatchSize)
        {
            return Result.Failure<IReadOnlyList<ExecutionResultDto>>(
                Error.Validation("batch.too_large", $"A batch may contain at most {MaxBatchSize} items."));
        }

        var requests = request.ArgumentSets.Select(arguments => new AgentExecutionRequest
        {
            AgentId = request.AgentId,
            Capability = request.Capability,
            ArgumentsJson = arguments
        });

        var results = await runtime
            .ExecuteBatchAsync(requests, request.MaxDegreeOfParallelism, cancellationToken)
            .ConfigureAwait(false);

        return Result.Success<IReadOnlyList<ExecutionResultDto>>(
            [.. results.Select(mapper.Map<ExecutionResultDto>)]);
    }
}

// ---------------------------------------------------------------------------
// Lifecycle
// ---------------------------------------------------------------------------

public enum LifecycleAction
{
    Initialize = 0,
    Start = 1,
    Pause = 2,
    Resume = 3,
    Stop = 4,
    Destroy = 5
}

public sealed record ChangeAgentLifecycleCommand(Guid AgentId, LifecycleAction Action) : IRequest<Result>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ManageAgentLifecycle;
}

public sealed class ChangeAgentLifecycleHandler(IAgentLifecycleManager lifecycle)
    : IRequestHandler<ChangeAgentLifecycleCommand, Result>
{
    public Task<Result> Handle(ChangeAgentLifecycleCommand request, CancellationToken cancellationToken)
        => request.Action switch
        {
            LifecycleAction.Initialize => lifecycle.InitializeAgentAsync(request.AgentId, cancellationToken),
            LifecycleAction.Start => lifecycle.StartAgentAsync(request.AgentId, cancellationToken),
            LifecycleAction.Pause => lifecycle.PauseAgentAsync(request.AgentId, cancellationToken),
            LifecycleAction.Resume => lifecycle.ResumeAgentAsync(request.AgentId, cancellationToken),
            LifecycleAction.Stop => lifecycle.StopAgentAsync(request.AgentId, cancellationToken),
            LifecycleAction.Destroy => lifecycle.DestroyAgentAsync(request.AgentId, cancellationToken),
            _ => Task.FromResult(Result.Failure(Error.Validation("lifecycle.unknown_action", $"Unknown action '{request.Action}'.")))
        };
}

