using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Extensions;

namespace AgentSystem.Application.Agents;

/// <summary>
/// Everything one agent invocation needs: who asked, what they asked for, and
/// the scoped services the agent may use. Created per execution by the runtime
/// and passed down the pipeline, so an agent never resolves services itself.
/// </summary>
public sealed class AgentContext
{
    private readonly Dictionary<string, object?> _items = new(StringComparer.OrdinalIgnoreCase);

    public required Guid AgentId { get; init; }

    public required string AgentName { get; init; }

    public required Guid TenantId { get; init; }

    public Guid? UserId { get; init; }

    public string? UserName { get; init; }

    public required string CorrelationId { get; init; }

    public Guid? ConversationId { get; init; }

    public required AgentConfiguration Configuration { get; init; }

    /// <summary>Permissions held by the caller, already resolved by the evaluator.</summary>
    public IReadOnlyCollection<string> CallerPermissions { get; init; } = [];

    /// <summary>Services the agent is allowed to touch. Populated by the runtime.</summary>
    public required IServiceProvider Services { get; init; }

    public CancellationToken CancellationToken { get; init; }

    /// <summary>Scratch space shared between pipeline middlewares and the agent body.</summary>
    public IDictionary<string, object?> Items => _items;

    public T? GetItem<T>(string key) => _items.TryGetValue(key, out var value) && value is T typed ? typed : default;

    public void SetItem(string key, object? value) => _items[key] = value;

    public bool HasPermission(string permission)
        => CallerPermissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
}

/// <summary>A request to run one capability on one agent.</summary>
public sealed record AgentExecutionRequest
{
    public required Guid AgentId { get; init; }

    /// <summary>Name of the capability to invoke, as declared by the agent.</summary>
    public required string Capability { get; init; }

    /// <summary>JSON arguments matching the capability's input schema.</summary>
    public string ArgumentsJson { get; init; } = "{}";

    public Guid? ConversationId { get; init; }

    /// <summary>Free-text prompt for conversational capabilities.</summary>
    public string? Prompt { get; init; }

    public bool Stream { get; init; }

    public bool BypassCache { get; init; }

    /// <summary>Overrides the agent's configured timeout for this call only.</summary>
    public int? TimeoutSecondsOverride { get; init; }

    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    public T? GetArguments<T>() => ArgumentsJson.FromJson<T>();

    public JsonElement Arguments
        => JsonDocument.Parse(string.IsNullOrWhiteSpace(ArgumentsJson) ? "{}" : ArgumentsJson).RootElement;
}

/// <summary>The outcome of one capability invocation.</summary>
public sealed record AgentExecutionResult
{
    public required bool Succeeded { get; init; }

    /// <summary>Human-readable answer, when the capability produces prose.</summary>
    public string? Output { get; init; }

    /// <summary>Structured result, when the capability produces data.</summary>
    public string? DataJson { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public TokenUsage Usage { get; init; } = TokenUsage.Empty;

    public decimal EstimatedCost { get; init; }

    public long DurationMs { get; init; }

    public string? ProviderKey { get; init; }

    public string? Model { get; init; }

    public bool FromCache { get; init; }

    /// <summary>True when the work was parked for later because the system is offline.</summary>
    public bool Queued { get; init; }

    public Guid? ExecutionId { get; init; }

    public IReadOnlyList<string>? Citations { get; init; }

    public IReadOnlyDictionary<string, object?>? Metadata { get; init; }

    public static AgentExecutionResult Ok(string? output, string? dataJson = null, TokenUsage? usage = null, decimal cost = 0m)
        => new() { Succeeded = true, Output = output, DataJson = dataJson, Usage = usage ?? TokenUsage.Empty, EstimatedCost = cost };

    public static AgentExecutionResult Data<T>(T value, string? output = null)
        => new() { Succeeded = true, DataJson = value.ToJson(), Output = output };

    public static AgentExecutionResult Fail(string errorCode, string errorMessage)
        => new() { Succeeded = false, ErrorCode = errorCode, ErrorMessage = errorMessage };

    public static AgentExecutionResult QueuedForLater(Guid queueItemId)
        => new()
        {
            Succeeded = true,
            Queued = true,
            Output = "The request was queued and will be processed once connectivity is restored.",
            Metadata = new Dictionary<string, object?> { ["queueItemId"] = queueItemId }
        };

    public AgentExecutionResult WithTiming(long durationMs, Guid? executionId = null)
        => this with { DurationMs = durationMs, ExecutionId = executionId ?? ExecutionId };

    public AgentExecutionResult WithAttribution(string? providerKey, string? model, bool fromCache = false)
        => this with { ProviderKey = providerKey, Model = model, FromCache = fromCache };
}

/// <summary>
/// Marks a method on a <c>BaseAgent</c> subclass as an invocable capability.
/// The runtime discovers these by reflection, so declaring a capability is a
/// one-attribute change - see the customisation guide.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class AgentCapabilityAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public string? Description { get; set; }

    /// <summary>Permissions the caller must hold; all are required.</summary>
    public string[] RequiredPermissions { get; set; } = [];

    /// <summary>JSON Schema for the arguments. Defaults to an open object.</summary>
    public string InputSchema { get; set; } = "{}";

    public string? OutputSchema { get; set; }

    /// <summary>When true the result may be served from the response cache.</summary>
    public bool Cacheable { get; set; }

    public int CacheSeconds { get; set; } = 300;
}

/// <summary>Delegate signature every capability method must match.</summary>
public delegate Task<AgentExecutionResult> CapabilityHandler(AgentExecutionRequest request, AgentContext context);

/// <summary>A capability discovered on an agent, together with its metadata.</summary>
public sealed record CapabilityDescriptor(
    string Name,
    string? Description,
    string InputSchema,
    string? OutputSchema,
    IReadOnlyList<string> RequiredPermissions,
    bool Cacheable,
    int CacheSeconds,
    CapabilityHandler Handler);
