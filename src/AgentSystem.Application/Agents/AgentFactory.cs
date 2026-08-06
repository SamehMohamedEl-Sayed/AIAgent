using System.Collections.Concurrent;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents;

/// <summary>
/// Creates runtime agent instances from stored definitions.
///
/// Resolution order for a definition:
/// 1. <c>Agent.ImplementationType</c>, when set (plug-in agents);
/// 2. the CLR type registered against <c>Agent.Type</c>;
/// 3. failure - the caller gets an explicit error rather than a silent default.
/// </summary>
public interface IAgentFactory
{
    /// <summary>Creates an unbound instance of a specific agent class.</summary>
    T Create<T>() where T : BaseAgent;

    /// <summary>Creates and binds a runtime instance for a stored definition.</summary>
    BaseAgent Create(Agent definition);

    void RegisterAgentType(AgentType agentType, Type implementation);

    /// <summary>Registers a named implementation addressable by <c>Agent.ImplementationType</c>.</summary>
    void RegisterNamedType(string name, Type implementation);

    Type? GetImplementation(AgentType agentType);

    /// <summary>Default configuration applied to newly created agents of a type.</summary>
    AgentConfiguration GetAgentConfiguration(AgentType agentType);

    void SetDefaultConfiguration(AgentType agentType, AgentConfiguration configuration);

    IReadOnlyDictionary<AgentType, Type> RegisteredTypes { get; }
}

public sealed class AgentFactory : IAgentFactory
{
    private readonly IServiceProvider _services;
    private readonly ILogger<AgentFactory> _logger;
    private readonly ConcurrentDictionary<AgentType, Type> _typeMap = new();
    private readonly ConcurrentDictionary<string, Type> _namedMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<AgentType, AgentConfiguration> _defaults = new();

    public AgentFactory(IServiceProvider services, ILogger<AgentFactory> logger)
    {
        _services = services;
        _logger = logger;
    }

    public IReadOnlyDictionary<AgentType, Type> RegisteredTypes => _typeMap;

    public void RegisterAgentType(AgentType agentType, Type implementation)
    {
        EnsureAssignable(implementation);
        _typeMap[agentType] = implementation;
        _namedMap[implementation.FullName ?? implementation.Name] = implementation;
        _namedMap[implementation.Name] = implementation;
        _logger.LogDebug("Registered agent type {AgentType} -> {Implementation}", agentType, implementation.Name);
    }

    public void RegisterNamedType(string name, Type implementation)
    {
        EnsureAssignable(implementation);
        _namedMap[name] = implementation;
    }

    private static void EnsureAssignable(Type implementation)
    {
        if (!typeof(BaseAgent).IsAssignableFrom(implementation) || implementation.IsAbstract)
        {
            throw new ArgumentException(
                $"'{implementation.FullName}' must be a concrete type deriving from {nameof(BaseAgent)}.",
                nameof(implementation));
        }
    }

    public Type? GetImplementation(AgentType agentType) => _typeMap.GetValueOrDefault(agentType);

    public AgentConfiguration GetAgentConfiguration(AgentType agentType)
        => _defaults.GetValueOrDefault(agentType) ?? AgentConfiguration.Default();

    public void SetDefaultConfiguration(AgentType agentType, AgentConfiguration configuration)
        => _defaults[agentType] = configuration;

    public T Create<T>() where T : BaseAgent
        => ActivatorUtilities.CreateInstance<T>(_services);

    public BaseAgent Create(Agent definition)
    {
        var implementation = ResolveImplementation(definition);

        if (implementation is null)
        {
            throw new InvalidOperationException(
                $"No implementation is registered for agent '{definition.Name}' " +
                $"(type {definition.Type}, implementation '{definition.ImplementationType ?? "none"}'). " +
                "Register one with IAgentFactory.RegisterAgentType or RegisterNamedType at startup.");
        }

        var agent = (BaseAgent)ActivatorUtilities.CreateInstance(_services, implementation);
        agent.Bind(definition.Id, definition.Name, definition.Configuration);
        return agent;
    }

    private Type? ResolveImplementation(Agent definition)
    {
        if (!string.IsNullOrWhiteSpace(definition.ImplementationType) &&
            _namedMap.TryGetValue(definition.ImplementationType, out var named))
        {
            return named;
        }

        // Fall back to a type-name lookup across loaded assemblies so a plug-in
        // dropped into the app directory works without an explicit registration.
        if (!string.IsNullOrWhiteSpace(definition.ImplementationType))
        {
            var probed = Type.GetType(definition.ImplementationType, throwOnError: false);
            if (probed is not null && typeof(BaseAgent).IsAssignableFrom(probed) && !probed.IsAbstract)
            {
                _namedMap[definition.ImplementationType] = probed;
                return probed;
            }
        }

        return _typeMap.GetValueOrDefault(definition.Type);
    }
}
