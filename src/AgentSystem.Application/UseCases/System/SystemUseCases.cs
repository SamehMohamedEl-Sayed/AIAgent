using AgentSystem.Application.Agents;
using AgentSystem.Application.Agents.Pipeline;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;
using CacheKeys = AgentSystem.SharedKernel.Constants.CacheKeys;
using AgentSystem.SharedKernel.Results;
using MediatR;

namespace AgentSystem.Application.UseCases.System;

/// <summary>Operational snapshot: connectivity, providers, queue depth, pipeline shape.</summary>
public sealed record GetSystemStatusQuery : IRequest<Result<SystemStatusDto>>;

public sealed class GetSystemStatusHandler(
    IAIProviderFactory providers,
    IOfflineStateManager offline,
    IOfflineQueue queue,
    IAgentRegistry registry,
    IAgentPipeline pipeline)
    : IRequestHandler<GetSystemStatusQuery, Result<SystemStatusDto>>
{
    public async Task<Result<SystemStatusDto>> Handle(GetSystemStatusQuery request, CancellationToken cancellationToken)
    {
        var health = await providers.CheckAllAsync(cancellationToken).ConfigureAwait(false);
        var statistics = await queue.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);

        var statuses = health.Select(h =>
        {
            var service = providers.Get(h.ProviderKey);
            return new ProviderStatusDto(h.ProviderKey, service.Kind.ToString(), h.IsAvailable, service.SupportsOfflineOperation, h.LatencyMs, h.Detail);
        }).ToArray();

        return Result.Success(new SystemStatusDto
        {
            ConnectivityState = offline.State.ToString(),
            Providers = statuses,
            QueuePending = statistics.Pending,
            QueueDeadLettered = statistics.DeadLettered,
            RegisteredAgents = registry.Count,
            PipelineStages = pipeline.Stages
        });
    }
}

public sealed record ListModelsQuery(string? ProviderKey = null) : IRequest<Result<IReadOnlyList<ModelDto>>>;

public sealed class ListModelsHandler(IAIProviderFactory providers, ICacheService cache)
    : IRequestHandler<ListModelsQuery, Result<IReadOnlyList<ModelDto>>>
{
    public async Task<Result<IReadOnlyList<ModelDto>>> Handle(ListModelsQuery request, CancellationToken cancellationToken)
    {
        var keys = request.ProviderKey is null
            ? providers.RegisteredKeys
            : [request.ProviderKey];

        var models = new List<ModelDto>();

        foreach (var key in keys)
        {
            if (!providers.IsRegistered(key))
            {
                continue;
            }

            // The catalogue rarely changes; caching it avoids a network round-trip per page load.
            var cached = await cache.GetOrCreateAsync(
                CacheKeys.ProviderModels(key),
                async token =>
                {
                    var service = providers.Get(key);
                    var available = await service.GetAvailableModelsAsync(token).ConfigureAwait(false);
                    return available.Select(m => new ModelDto(
                        m.Id, m.DisplayName, m.Provider.ToString(), m.ContextWindow,
                        m.SupportsFunctions, m.SupportsEmbeddings, m.IsLocal)).ToArray();
                },
                TimeSpan.FromMinutes(15),
                cancellationToken).ConfigureAwait(false);

            models.AddRange(cached);
        }

        return Result.Success<IReadOnlyList<ModelDto>>(models);
    }
}

/// <summary>Forces an immediate connectivity probe rather than waiting for the background poll.</summary>
public sealed record ProbeConnectivityCommand : IRequest<Result<string>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ConfigureSystem;
}

public sealed class ProbeConnectivityHandler(IOfflineStateManager offline)
    : IRequestHandler<ProbeConnectivityCommand, Result<string>>
{
    public async Task<Result<string>> Handle(ProbeConnectivityCommand request, CancellationToken cancellationToken)
    {
        var state = await offline.ProbeAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success(state.ToString());
    }
}

public sealed record GetQueueStatisticsQuery : IRequest<Result<QueueStatistics>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ViewTelemetry;
}

public sealed class GetQueueStatisticsHandler(IOfflineQueue queue)
    : IRequestHandler<GetQueueStatisticsQuery, Result<QueueStatistics>>
{
    public async Task<Result<QueueStatistics>> Handle(GetQueueStatisticsQuery request, CancellationToken cancellationToken)
        => Result.Success(await queue.GetStatisticsAsync(cancellationToken).ConfigureAwait(false));
}

/// <summary>Returns dead-lettered AI requests to the pending queue for another attempt.</summary>
public sealed record ReplayDeadLetterCommand(int MaxItems = 100) : IRequest<Result<int>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ConfigureSystem;
}

public sealed class ReplayDeadLetterHandler(IOfflineQueue queue)
    : IRequestHandler<ReplayDeadLetterCommand, Result<int>>
{
    public async Task<Result<int>> Handle(ReplayDeadLetterCommand request, CancellationToken cancellationToken)
    {
        var replayed = await queue.ReplayDeadLetterAsync(Math.Clamp(request.MaxItems, 1, 10_000), cancellationToken).ConfigureAwait(false);
        return Result.Success(replayed);
    }
}

