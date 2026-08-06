using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.Domain.Exceptions;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Agents;

/// <summary>
/// Aggregate root for an agent definition. It owns its capabilities, its
/// permission requirements and the history of its executions.
///
/// The runtime behaviour lives in the Application layer (<c>BaseAgent</c>);
/// this type is the persistent, transactional record of what an agent *is*.
/// </summary>
public sealed class Agent : AggregateRoot, ITenantScoped, ISoftDeletable
{
    private readonly List<AgentCapability> _capabilities = [];
    private readonly List<AgentExecution> _executions = [];
    private readonly List<string> _requiredPermissions = [];
    private readonly List<AgentDataSource> _dataSources = [];

    private Agent()
    {
    }

    private Agent(
        Guid id,
        Guid tenantId,
        string name,
        string? description,
        AgentType type,
        AgentConfiguration configuration)
        : base(id)
    {
        TenantId = tenantId;
        Name = name;
        Description = description;
        Type = type;
        Configuration = configuration;
        State = AgentState.Idle;
        IsEnabled = true;
    }

    public Guid TenantId { get; set; }

    public string Name { get; private set; } = null!;

    public string? Description { get; private set; }

    public AgentType Type { get; private set; }

    public AgentState State { get; private set; }

    public AgentConfiguration Configuration { get; private set; } = null!;

    public bool IsEnabled { get; private set; }

    /// <summary>
    /// Optional CLR type name for agents whose behaviour is supplied by a plug-in
    /// assembly. When null the factory resolves the implementation from <see cref="Type"/>.
    /// </summary>
    public string? ImplementationType { get; private set; }

    public DateTimeOffset? LastExecutedAt { get; private set; }

    public long TotalExecutions { get; private set; }

    public long FailedExecutions { get; private set; }

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public IReadOnlyCollection<AgentCapability> Capabilities => _capabilities.AsReadOnly();

    public IReadOnlyCollection<AgentExecution> Executions => _executions.AsReadOnly();

    public IReadOnlyCollection<AgentDataSource> DataSources => _dataSources.AsReadOnly();

    /// <summary>Permissions the caller must hold to execute this agent at all.</summary>
    public IReadOnlyCollection<string> RequiredPermissions => _requiredPermissions.AsReadOnly();

    public double SuccessRate => TotalExecutions == 0
        ? 1d
        : (TotalExecutions - FailedExecutions) / (double)TotalExecutions;

    public static Agent Create(
        Guid tenantId,
        string name,
        AgentType type,
        AgentConfiguration configuration,
        string? description = null,
        string? implementationType = null,
        IEnumerable<string>? requiredPermissions = null)
    {
        Guard.AgainstEmpty(tenantId);
        Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(name), 200);
        Guard.AgainstNull(configuration);

        if (type == AgentType.Custom && string.IsNullOrWhiteSpace(implementationType))
        {
            throw new DomainValidationException(
                "agent.custom_requires_implementation",
                "A Custom agent must declare the implementation type that provides its behaviour.");
        }

        var agent = new Agent(Guid.NewGuid(), tenantId, name.Trim(), description, type, configuration)
        {
            ImplementationType = implementationType
        };

        if (requiredPermissions is not null)
        {
            agent._requiredPermissions.AddRange(requiredPermissions.Distinct(StringComparer.Ordinal));
        }

        agent.Raise(new AgentCreatedEvent(agent.Id, tenantId, agent.Name, type));
        return agent;
    }

    public void Rename(string name)
    {
        Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(name), 200);
        if (string.Equals(Name, name.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        Name = name.Trim();
        Raise(new AgentUpdatedEvent(Id, TenantId, [nameof(Name)]));
    }

    public void Describe(string? description)
    {
        Description = description;
        Raise(new AgentUpdatedEvent(Id, TenantId, [nameof(Description)]));
    }

    public void Reconfigure(AgentConfiguration configuration)
    {
        Guard.AgainstNull(configuration);
        if (Configuration == configuration)
        {
            return;
        }

        Configuration = configuration;
        Raise(new AgentUpdatedEvent(Id, TenantId, [nameof(Configuration)]));
    }

    public void Enable() => SetEnabled(true);

    public void Disable() => SetEnabled(false);

    private void SetEnabled(bool enabled)
    {
        if (IsEnabled == enabled)
        {
            return;
        }

        IsEnabled = enabled;
        if (!enabled && State is AgentState.Processing)
        {
            TransitionTo(AgentState.Stopped);
        }

        Raise(new AgentUpdatedEvent(Id, TenantId, [nameof(IsEnabled)]));
    }

    /// <summary>
    /// Legal state transitions. Anything not listed is rejected, which keeps the
    /// lifecycle manager honest and makes illegal states unrepresentable in storage.
    /// </summary>
    private static readonly Dictionary<AgentState, AgentState[]> AllowedTransitions = new()
    {
        [AgentState.Idle] = [AgentState.Initializing, AgentState.Destroyed],
        [AgentState.Initializing] = [AgentState.Ready, AgentState.Failed, AgentState.Error],
        [AgentState.Ready] = [AgentState.Processing, AgentState.Paused, AgentState.Stopped, AgentState.Destroyed, AgentState.Error],
        [AgentState.Processing] = [AgentState.Completed, AgentState.Failed, AgentState.Error, AgentState.Stopped, AgentState.Paused],
        [AgentState.Paused] = [AgentState.Ready, AgentState.Stopped, AgentState.Destroyed],
        [AgentState.Completed] = [AgentState.Ready, AgentState.Processing, AgentState.Stopped, AgentState.Destroyed],
        [AgentState.Failed] = [AgentState.Initializing, AgentState.Ready, AgentState.Stopped, AgentState.Destroyed],
        [AgentState.Error] = [AgentState.Initializing, AgentState.Stopped, AgentState.Destroyed],
        [AgentState.Stopped] = [AgentState.Initializing, AgentState.Destroyed],
        [AgentState.Destroyed] = []
    };

    public bool CanTransitionTo(AgentState target)
        => AllowedTransitions.TryGetValue(State, out var allowed) && allowed.Contains(target);

    public void TransitionTo(AgentState target)
    {
        if (State == target)
        {
            return;
        }

        if (!CanTransitionTo(target))
        {
            throw new InvalidStateTransitionException(nameof(Agent), State.ToString(), target.ToString());
        }

        var previous = State;
        State = target;
        Raise(new AgentStateChangedEvent(Id, previous, target));
    }

    public AgentCapability AddCapability(
        string name,
        string? description,
        string inputSchema,
        string? outputSchema = null,
        IEnumerable<string>? requiredPermissions = null,
        bool isEnabled = true)
    {
        Guard.AgainstNullOrWhiteSpace(name);

        if (_capabilities.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessRuleViolationException(
                "agent.capability_duplicate",
                $"Capability '{name}' is already declared on agent '{Name}'.");
        }

        var capability = AgentCapability.Create(Id, name, description, inputSchema, outputSchema, requiredPermissions, isEnabled);
        _capabilities.Add(capability);
        Raise(new AgentUpdatedEvent(Id, TenantId, [nameof(Capabilities)]));
        return capability;
    }

    public void RemoveCapability(string name)
    {
        var capability = _capabilities.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (capability is null)
        {
            return;
        }

        _capabilities.Remove(capability);
        Raise(new AgentUpdatedEvent(Id, TenantId, [nameof(Capabilities)]));
    }

    public AgentCapability? FindCapability(string name)
        => _capabilities.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public void AttachDataSource(string key, string kind, string connectionRef, bool isReadOnly = true)
    {
        if (_dataSources.Any(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessRuleViolationException("agent.datasource_duplicate", $"Data source '{key}' is already attached.");
        }

        _dataSources.Add(AgentDataSource.Create(Id, key, kind, connectionRef, isReadOnly));
    }

    public void DetachDataSource(string key)
    {
        var source = _dataSources.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));
        if (source is not null)
        {
            _dataSources.Remove(source);
        }
    }

    public void GrantRequiredPermissions(IEnumerable<string> permissions)
    {
        var added = permissions
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Where(p => !_requiredPermissions.Contains(p, StringComparer.Ordinal))
            .ToArray();

        if (added.Length == 0)
        {
            return;
        }

        _requiredPermissions.AddRange(added);
        Raise(new PermissionChangedEvent(Id, nameof(Agent), added, []));
    }

    public void RevokeRequiredPermissions(IEnumerable<string> permissions)
    {
        var removed = permissions.Where(p => _requiredPermissions.Remove(p)).ToArray();
        if (removed.Length > 0)
        {
            Raise(new PermissionChangedEvent(Id, nameof(Agent), [], removed));
        }
    }

    /// <summary>Opens an execution record. Call <see cref="CompleteExecution"/> or <see cref="FailExecution"/> to close it.</summary>
    public AgentExecution BeginExecution(string capability, string? input, Guid? userId, string correlationId)
    {
        if (!IsEnabled)
        {
            throw new BusinessRuleViolationException("agent.disabled", $"Agent '{Name}' is disabled.");
        }

        if (State is AgentState.Destroyed or AgentState.Stopped)
        {
            throw new BusinessRuleViolationException("agent.not_runnable", $"Agent '{Name}' is {State} and cannot execute.");
        }

        var execution = AgentExecution.Start(Id, capability, input, userId, correlationId);
        _executions.Add(execution);
        TotalExecutions++;
        LastExecutedAt = execution.StartedAt;

        if (State is not AgentState.Processing)
        {
            TransitionTo(State is AgentState.Idle ? AgentState.Initializing : AgentState.Processing);
            if (State is AgentState.Initializing)
            {
                TransitionTo(AgentState.Ready);
                TransitionTo(AgentState.Processing);
            }
        }

        return execution;
    }

    public void CompleteExecution(AgentExecution execution, string? output, TokenAccounting tokens, decimal estimatedCost)
    {
        execution.Complete(output, tokens, estimatedCost);

        if (State is AgentState.Processing)
        {
            TransitionTo(AgentState.Completed);
        }

        Raise(new AgentExecutedEvent(
            Id,
            execution.Id,
            execution.Capability,
            execution.DurationMs ?? 0,
            tokens.PromptTokens,
            tokens.CompletionTokens,
            estimatedCost));
    }

    public void FailExecution(AgentExecution execution, string errorCode, string errorMessage, bool fatal = false)
    {
        execution.Fail(errorCode, errorMessage);
        FailedExecutions++;

        if (State is AgentState.Processing)
        {
            TransitionTo(fatal ? AgentState.Error : AgentState.Failed);
        }

        Raise(new AgentFailedEvent(Id, execution.Id, execution.Capability, errorCode, errorMessage));
    }

    public void MarkDeleted(Guid? deletedBy)
    {
        IsDeleted = true;
        DeletedAt = DateTimeOffset.UtcNow;
        DeletedBy = deletedBy;
        Raise(new AgentDeletedEvent(Id, TenantId));
    }
}

/// <summary>A single callable function exposed by an agent.</summary>
public sealed class AgentCapability : Entity
{
    private readonly List<string> _requiredPermissions = [];

    private AgentCapability()
    {
    }

    public Guid AgentId { get; private set; }

    public string Name { get; private set; } = null!;

    public string? Description { get; private set; }

    /// <summary>JSON Schema describing the arguments the capability accepts.</summary>
    public string InputSchema { get; private set; } = "{}";

    public string? OutputSchema { get; private set; }

    public bool IsEnabled { get; private set; }

    public IReadOnlyCollection<string> RequiredPermissions => _requiredPermissions.AsReadOnly();

    internal static AgentCapability Create(
        Guid agentId,
        string name,
        string? description,
        string inputSchema,
        string? outputSchema,
        IEnumerable<string>? requiredPermissions,
        bool isEnabled)
    {
        var capability = new AgentCapability
        {
            AgentId = agentId,
            Name = name.Trim(),
            Description = description,
            InputSchema = string.IsNullOrWhiteSpace(inputSchema) ? "{}" : inputSchema,
            OutputSchema = outputSchema,
            IsEnabled = isEnabled
        };

        if (requiredPermissions is not null)
        {
            capability._requiredPermissions.AddRange(requiredPermissions.Distinct(StringComparer.Ordinal));
        }

        return capability;
    }

    public void SetEnabled(bool enabled) => IsEnabled = enabled;

    public void UpdateSchemas(string inputSchema, string? outputSchema)
    {
        InputSchema = string.IsNullOrWhiteSpace(inputSchema) ? "{}" : inputSchema;
        OutputSchema = outputSchema;
    }
}

/// <summary>Where an agent is allowed to read from or write to.</summary>
public sealed class AgentDataSource : Entity
{
    private AgentDataSource()
    {
    }

    public Guid AgentId { get; private set; }

    /// <summary>Logical name the agent uses to address the source.</summary>
    public string Key { get; private set; } = null!;

    /// <summary>Provider discriminator: <c>sql</c>, <c>vector</c>, <c>excel</c>, <c>csv</c>, <c>rest</c>.</summary>
    public string Kind { get; private set; } = null!;

    /// <summary>Configuration key or connection-string name; never the secret itself.</summary>
    public string ConnectionRef { get; private set; } = null!;

    public bool IsReadOnly { get; private set; }

    internal static AgentDataSource Create(Guid agentId, string key, string kind, string connectionRef, bool isReadOnly)
        => new()
        {
            AgentId = agentId,
            Key = Guard.AgainstNullOrWhiteSpace(key).Trim(),
            Kind = Guard.AgainstNullOrWhiteSpace(kind).Trim().ToLowerInvariant(),
            ConnectionRef = Guard.AgainstNullOrWhiteSpace(connectionRef),
            IsReadOnly = isReadOnly
        };
}

/// <summary>Token counts for one model round-trip.</summary>
public readonly record struct TokenAccounting(int PromptTokens, int CompletionTokens)
{
    public int TotalTokens => PromptTokens + CompletionTokens;

    public static TokenAccounting None => new(0, 0);

    public static TokenAccounting operator +(TokenAccounting a, TokenAccounting b)
        => new(a.PromptTokens + b.PromptTokens, a.CompletionTokens + b.CompletionTokens);
}

/// <summary>An audited record of one agent invocation.</summary>
public sealed class AgentExecution : Entity
{
    private AgentExecution()
    {
    }

    public Guid AgentId { get; private set; }

    public string Capability { get; private set; } = null!;

    public ExecutionStatus Status { get; private set; }

    public string? Input { get; private set; }

    public string? Output { get; private set; }

    public string? ErrorCode { get; private set; }

    public string? ErrorMessage { get; private set; }

    public Guid? UserId { get; private set; }

    public string CorrelationId { get; private set; } = null!;

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public long? DurationMs { get; private set; }

    public int PromptTokens { get; private set; }

    public int CompletionTokens { get; private set; }

    public decimal EstimatedCost { get; private set; }

    /// <summary>Which provider actually served the request (may differ after failover).</summary>
    public string? ProviderKey { get; private set; }

    public string? Model { get; private set; }

    public bool ServedFromCache { get; private set; }

    internal static AgentExecution Start(Guid agentId, string capability, string? input, Guid? userId, string correlationId)
        => new()
        {
            AgentId = agentId,
            Capability = Guard.AgainstNullOrWhiteSpace(capability),
            Input = input,
            UserId = userId,
            CorrelationId = correlationId,
            Status = ExecutionStatus.Running,
            StartedAt = DateTimeOffset.UtcNow
        };

    public void AttributeTo(string providerKey, string? model, bool servedFromCache = false)
    {
        ProviderKey = providerKey;
        Model = model;
        ServedFromCache = servedFromCache;
    }

    internal void Complete(string? output, TokenAccounting tokens, decimal estimatedCost)
    {
        EnsureOpen();
        Output = output;
        PromptTokens = tokens.PromptTokens;
        CompletionTokens = tokens.CompletionTokens;
        EstimatedCost = estimatedCost;
        Status = ExecutionStatus.Succeeded;
        Close();
    }

    internal void Fail(string errorCode, string errorMessage)
    {
        EnsureOpen();
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        Status = ExecutionStatus.Failed;
        Close();
    }

    public void Cancel()
    {
        EnsureOpen();
        Status = ExecutionStatus.Cancelled;
        Close();
    }

    public void TimeOut()
    {
        EnsureOpen();
        Status = ExecutionStatus.TimedOut;
        ErrorCode = "execution.timeout";
        ErrorMessage = "The agent execution exceeded its configured timeout.";
        Close();
    }

    private void EnsureOpen()
    {
        if (Status is not (ExecutionStatus.Running or ExecutionStatus.Pending or ExecutionStatus.Queued))
        {
            throw new InvalidStateTransitionException(nameof(AgentExecution), Status.ToString(), "closed");
        }
    }

    private void Close()
    {
        FinishedAt = DateTimeOffset.UtcNow;
        DurationMs = (long)(FinishedAt.Value - StartedAt).TotalMilliseconds;
    }
}
