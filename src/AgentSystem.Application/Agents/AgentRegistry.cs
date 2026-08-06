using System.Collections.Concurrent;
using System.Reflection;
using AgentSystem.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents;

/// <summary>
/// In-process directory of live agent instances. Lets one agent address
/// another by id (agent-to-agent messaging) without going through the database.
///
/// The registry holds weak-ish references in the sense that entries are removed
/// on unregister; nothing keeps a destroyed agent alive.
/// </summary>
public interface IAgentRegistry
{
    void RegisterAgent(Guid agentId, BaseAgent agent);

    BaseAgent? GetAgent(Guid agentId);

    IReadOnlyCollection<BaseAgent> GetAllAgents();

    /// <summary>Scans assemblies for <see cref="BaseAgent"/> subclasses and registers them with the factory.</summary>
    IReadOnlyList<DiscoveredAgentType> DiscoverAgents(params Assembly[] assemblies);

    bool UnregisterAgent(Guid agentId);

    int Count { get; }

    void Clear();
}

public sealed record DiscoveredAgentType(Type Implementation, AgentType AgentType, IReadOnlyList<string> Capabilities);

public sealed class AgentRegistry : IAgentRegistry
{
    private readonly ConcurrentDictionary<Guid, BaseAgent> _agents = new();
    private readonly IAgentFactory _factory;
    private readonly ILogger<AgentRegistry> _logger;

    public AgentRegistry(IAgentFactory factory, ILogger<AgentRegistry> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public int Count => _agents.Count;

    public void RegisterAgent(Guid agentId, BaseAgent agent)
    {
        _agents[agentId] = agent;
        _logger.LogDebug("Agent {AgentId} ({AgentName}) registered", agentId, agent.AgentName);
    }

    public BaseAgent? GetAgent(Guid agentId) => _agents.GetValueOrDefault(agentId);

    public IReadOnlyCollection<BaseAgent> GetAllAgents() => _agents.Values.ToArray();

    public bool UnregisterAgent(Guid agentId)
    {
        var removed = _agents.TryRemove(agentId, out var agent);
        if (removed)
        {
            _logger.LogDebug("Agent {AgentId} ({AgentName}) unregistered", agentId, agent!.AgentName);
        }

        return removed;
    }

    public void Clear() => _agents.Clear();

    /// <summary>
    /// Reflection-based discovery. Each concrete <see cref="BaseAgent"/> found is
    /// registered against its declared <see cref="BaseAgent.AgentType"/> so that
    /// dropping a new agent class into the solution is enough to make it usable.
    /// </summary>
    public IReadOnlyList<DiscoveredAgentType> DiscoverAgents(params Assembly[] assemblies)
    {
        if (assemblies.Length == 0)
        {
            assemblies = [Assembly.GetExecutingAssembly()];
        }

        var discovered = new List<DiscoveredAgentType>();

        foreach (var assembly in assemblies)
        {
            IEnumerable<Type> types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                // A partially loadable plug-in assembly should not take down startup.
                _logger.LogWarning(ex, "Some types in {Assembly} could not be loaded during agent discovery", assembly.FullName);
                types = ex.Types.Where(t => t is not null)!;
            }

            foreach (var type in types.Where(t => typeof(BaseAgent).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass))
            {
                var capabilities = type
                    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Select(m => m.GetCustomAttribute<AgentCapabilityAttribute>())
                    .Where(a => a is not null)
                    .Select(a => a!.Name)
                    .ToArray();

                var agentType = ReadDeclaredAgentType(type);
                _factory.RegisterNamedType(type.FullName ?? type.Name, type);

                if (agentType is not null && _factory.GetImplementation(agentType.Value) is null)
                {
                    _factory.RegisterAgentType(agentType.Value, type);
                }

                discovered.Add(new DiscoveredAgentType(type, agentType ?? AgentType.Custom, capabilities));
                _logger.LogInformation(
                    "Discovered agent {Agent} ({AgentType}) with {Count} capabilities",
                    type.Name, agentType?.ToString() ?? "Custom", capabilities.Length);
            }
        }

        return discovered;
    }

    /// <summary>
    /// Reads the <c>AgentType</c> property without running a constructor, by
    /// looking for a compile-time constant returned from an auto-property or an
    /// expression body. Falls back to null when it cannot be determined statically.
    /// </summary>
    private static AgentType? ReadDeclaredAgentType(Type type)
    {
        var property = type.GetProperty(nameof(BaseAgent.AgentType), BindingFlags.Public | BindingFlags.Instance);
        if (property is null)
        {
            return null;
        }

        var attribute = type.GetCustomAttribute<AgentTypeAttribute>();
        if (attribute is not null)
        {
            return attribute.AgentType;
        }

        // Uninitialised instance avoids constructor dependencies while still
        // letting a simple expression-bodied property be read.
        try
        {
            var uninitialised = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
            return (AgentType?)property.GetValue(uninitialised);
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// Optional, explicit declaration of an agent's type. Preferred over reflection
/// probing when the <c>AgentType</c> property depends on instance state.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AgentTypeAttribute(AgentType agentType) : Attribute
{
    public AgentType AgentType { get; } = agentType;
}
