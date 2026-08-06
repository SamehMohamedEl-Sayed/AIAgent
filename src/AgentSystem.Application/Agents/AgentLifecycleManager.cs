using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Results;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents;

/// <summary>
/// Drives an agent through its lifecycle, keeping the stored definition and the
/// in-process registry in step. Every transition is validated by the aggregate,
/// so an illegal move fails here rather than corrupting state.
/// </summary>
public interface IAgentLifecycleManager
{
    Task<Result> InitializeAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    Task<Result> StartAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    Task<Result> PauseAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    Task<Result> ResumeAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    Task<Result> StopAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    Task<Result> DestroyAgentAsync(Guid agentId, CancellationToken cancellationToken = default);

    Task<Result<AgentState>> GetStateAsync(Guid agentId, CancellationToken cancellationToken = default);
}

public sealed class AgentLifecycleManager : IAgentLifecycleManager
{
    private readonly IAgentRepository _agents;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAgentFactory _factory;
    private readonly IAgentRegistry _registry;
    private readonly ILogger<AgentLifecycleManager> _logger;

    public AgentLifecycleManager(
        IAgentRepository agents,
        IUnitOfWork unitOfWork,
        IAgentFactory factory,
        IAgentRegistry registry,
        ILogger<AgentLifecycleManager> logger)
    {
        _agents = agents;
        _unitOfWork = unitOfWork;
        _factory = factory;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>
    /// Moves Idle -> Initializing -> Ready and materialises the runtime instance
    /// into the registry so subsequent executions skip construction.
    /// </summary>
    public Task<Result> InitializeAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => TransitionAsync(agentId, cancellationToken, agent =>
        {
            if (agent.State is AgentState.Idle)
            {
                agent.TransitionTo(AgentState.Initializing);
            }

            var runtime = _factory.Create(agent);
            _registry.RegisterAgent(agent.Id, runtime);
            agent.TransitionTo(AgentState.Ready);
        });

    /// <summary>Brings a Ready (or previously stopped) agent to Ready and registers it.</summary>
    public Task<Result> StartAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => TransitionAsync(agentId, cancellationToken, agent =>
        {
            if (!agent.IsEnabled)
            {
                agent.Enable();
            }

            switch (agent.State)
            {
                case AgentState.Ready:
                    break;

                case AgentState.Idle:
                    agent.TransitionTo(AgentState.Initializing);
                    agent.TransitionTo(AgentState.Ready);
                    break;

                case AgentState.Paused:
                case AgentState.Completed:
                    agent.TransitionTo(AgentState.Ready);
                    break;

                case AgentState.Stopped:
                case AgentState.Failed:
                case AgentState.Error:
                    agent.TransitionTo(AgentState.Initializing);
                    agent.TransitionTo(AgentState.Ready);
                    break;

                default:
                    throw new Domain.Exceptions.InvalidStateTransitionException(
                        nameof(Agent), agent.State.ToString(), nameof(AgentState.Ready));
            }

            if (_registry.GetAgent(agent.Id) is null)
            {
                _registry.RegisterAgent(agent.Id, _factory.Create(agent));
            }
        });

    public Task<Result> PauseAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => TransitionAsync(agentId, cancellationToken, agent => agent.TransitionTo(AgentState.Paused));

    public Task<Result> ResumeAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => TransitionAsync(agentId, cancellationToken, agent =>
        {
            if (agent.State is not AgentState.Paused)
            {
                throw new Domain.Exceptions.InvalidStateTransitionException(
                    nameof(Agent), agent.State.ToString(), nameof(AgentState.Ready));
            }

            agent.TransitionTo(AgentState.Ready);
        });

    /// <summary>Stops the agent and drops its runtime instance, freeing any held resources.</summary>
    public Task<Result> StopAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => TransitionAsync(agentId, cancellationToken, agent =>
        {
            agent.TransitionTo(AgentState.Stopped);
            _registry.UnregisterAgent(agent.Id);
        });

    /// <summary>Terminal transition: the agent can never run again without being re-created.</summary>
    public Task<Result> DestroyAgentAsync(Guid agentId, CancellationToken cancellationToken = default)
        => TransitionAsync(agentId, cancellationToken, agent =>
        {
            if (agent.State is not AgentState.Stopped)
            {
                agent.TransitionTo(AgentState.Stopped);
            }

            agent.TransitionTo(AgentState.Destroyed);
            agent.Disable();
            _registry.UnregisterAgent(agent.Id);
        });

    public async Task<Result<AgentState>> GetStateAsync(Guid agentId, CancellationToken cancellationToken = default)
    {
        var agent = await _agents.GetByIdAsync(agentId, cancellationToken).ConfigureAwait(false);
        return agent is null
            ? Result.Failure<AgentState>(Error.NotFound("agent.not_found", $"Agent '{agentId}' was not found."))
            : Result.Success(agent.State);
    }

    private async Task<Result> TransitionAsync(Guid agentId, CancellationToken cancellationToken, Action<Agent> transition)
    {
        var agent = await _agents.GetByIdAsync(agentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return Result.Failure(Error.NotFound("agent.not_found", $"Agent '{agentId}' was not found."));
        }

        var previous = agent.State;

        try
        {
            transition(agent);
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            _logger.LogWarning(ex, "Lifecycle transition rejected for agent {AgentId} in state {State}", agentId, previous);
            return Result.Failure(Error.Conflict(ex.Code, ex.Message));
        }

        _agents.Update(agent);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Agent {AgentId} moved {From} -> {To}", agentId, previous, agent.State);
        return Result.Success();
    }
}
