using System.Reflection;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents;

/// <summary>
/// Runtime behaviour of an agent. Subclasses declare capabilities by decorating
/// methods with <see cref="AgentCapabilityAttribute"/>; the base class discovers
/// them, checks permissions, and routes calls.
///
/// The persistent definition lives in <c>Domain.Entities.Agents.Agent</c>. This
/// type is transient - one instance per execution scope - so it may safely hold
/// per-request state.
/// </summary>
public abstract class BaseAgent : IAsyncDisposable
{
    private readonly Dictionary<string, CapabilityDescriptor> _capabilities = new(StringComparer.OrdinalIgnoreCase);
    private bool _capabilitiesDiscovered;

    protected BaseAgent(ILogger logger) => Logger = logger;

    public Guid AgentId { get; private set; }

    public string AgentName { get; private set; } = "unnamed";

    public abstract AgentType AgentType { get; }

    public AgentConfiguration Configuration { get; private set; } = AgentConfiguration.Default();

    public AgentState State { get; private set; } = AgentState.Idle;

    /// <summary>Permissions a caller needs before any capability of this agent may run.</summary>
    public virtual IReadOnlyList<string> RequiredPermissions => [];

    protected ILogger Logger { get; }

    /// <summary>Set for the duration of a single execution; null outside one.</summary>
    protected AgentContext? Context { get; private set; }

    protected IMemoryStore? Memory { get; private set; }

    /// <summary>
    /// Binds the runtime instance to its stored definition. Called by the
    /// factory before any capability runs.
    /// </summary>
    public void Bind(Guid agentId, string agentName, AgentConfiguration configuration)
    {
        AgentId = agentId;
        AgentName = agentName;
        Configuration = configuration;
        State = AgentState.Ready;
    }

    /// <summary>
    /// Reflects over the concrete type once and caches the capability table.
    /// Override <see cref="ConfigureCapabilities"/> to add capabilities that are
    /// not backed by an attributed method (for example, ones loaded from config).
    /// </summary>
    public IReadOnlyDictionary<string, CapabilityDescriptor> Capabilities
    {
        get
        {
            if (!_capabilitiesDiscovered)
            {
                DiscoverCapabilities();
                ConfigureCapabilities(_capabilities);
                _capabilitiesDiscovered = true;
            }

            return _capabilities;
        }
    }

    protected virtual void ConfigureCapabilities(IDictionary<string, CapabilityDescriptor> capabilities)
    {
    }

    private void DiscoverCapabilities()
    {
        var methods = GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(m => m.GetCustomAttribute<AgentCapabilityAttribute>() is not null);

        foreach (var method in methods)
        {
            var attribute = method.GetCustomAttribute<AgentCapabilityAttribute>()!;

            if (!IsValidCapabilitySignature(method))
            {
                throw new InvalidOperationException(
                    $"Capability '{attribute.Name}' on {GetType().Name}.{method.Name} must have the signature " +
                    $"Task<AgentExecutionResult>({nameof(AgentExecutionRequest)}, {nameof(AgentContext)}).");
            }

            var handler = (CapabilityHandler)Delegate.CreateDelegate(typeof(CapabilityHandler), this, method);

            _capabilities[attribute.Name] = new CapabilityDescriptor(
                attribute.Name,
                attribute.Description,
                attribute.InputSchema,
                attribute.OutputSchema,
                attribute.RequiredPermissions,
                attribute.Cacheable,
                attribute.CacheSeconds,
                handler);
        }
    }

    private static bool IsValidCapabilitySignature(MethodInfo method)
    {
        if (method.ReturnType != typeof(Task<AgentExecutionResult>))
        {
            return false;
        }

        var parameters = method.GetParameters();
        return parameters.Length == 2 &&
               parameters[0].ParameterType == typeof(AgentExecutionRequest) &&
               parameters[1].ParameterType == typeof(AgentContext);
    }

    /// <summary>
    /// Entry point used by the pipeline. Resolves the capability, enforces its
    /// permission requirements, then delegates to the handler.
    /// </summary>
    public async Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, AgentContext context)
    {
        Context = context;
        Memory = context.Services.GetService<IMemoryStore>();

        if (!Capabilities.TryGetValue(request.Capability, out var descriptor))
        {
            return AgentExecutionResult.Fail(
                "capability.not_found",
                $"Agent '{AgentName}' does not expose a capability named '{request.Capability}'.");
        }

        var missing = descriptor.RequiredPermissions
            .Concat(RequiredPermissions)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => !context.HasPermission(p))
            .ToArray();

        if (missing.Length > 0)
        {
            Logger.LogWarning(
                "Agent {AgentName} capability {Capability} denied for user {UserId}: missing {Missing}",
                AgentName, request.Capability, context.UserId, string.Join(", ", missing));

            return AgentExecutionResult.Fail(
                "permission.denied",
                $"Missing required permission(s): {string.Join(", ", missing)}.");
        }

        State = AgentState.Processing;

        try
        {
            await OnBeforeExecuteAsync(request, context).ConfigureAwait(false);
            var result = await descriptor.Handler(request, context).ConfigureAwait(false);
            await OnAfterExecuteAsync(request, context, result).ConfigureAwait(false);

            State = result.Succeeded ? AgentState.Completed : AgentState.Failed;
            return result;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            State = AgentState.Failed;
            return AgentExecutionResult.Fail("execution.cancelled", "The execution was cancelled.");
        }
        catch (Exception ex)
        {
            State = AgentState.Error;
            Logger.LogError(ex, "Agent {AgentName} failed executing {Capability}", AgentName, request.Capability);
            await OnErrorAsync(request, context, ex).ConfigureAwait(false);
            return AgentExecutionResult.Fail("execution.failed", ex.Message);
        }
        finally
        {
            Context = null;
        }
    }

    protected virtual Task OnBeforeExecuteAsync(AgentExecutionRequest request, AgentContext context) => Task.CompletedTask;

    protected virtual Task OnAfterExecuteAsync(AgentExecutionRequest request, AgentContext context, AgentExecutionResult result) => Task.CompletedTask;

    protected virtual Task OnErrorAsync(AgentExecutionRequest request, AgentContext context, Exception exception) => Task.CompletedTask;

    // -----------------------------------------------------------------------
    // Helpers available to every subclass
    // -----------------------------------------------------------------------

    /// <summary>Resolves the AI service for this agent's configured provider.</summary>
    protected IAIService Ai(AgentContext context)
        => context.Services.GetRequiredService<IAIProviderFactory>().Get(context.Configuration.ProviderKey);

    protected TService Service<TService>(AgentContext context) where TService : notnull
        => context.Services.GetRequiredService<TService>();

    /// <summary>
    /// Runs a prompt through the configured provider using the agent's own
    /// generation settings, prepending the system prompt when one is set.
    /// </summary>
    protected async Task<AIResponse> AskAsync(
        AgentContext context,
        string prompt,
        IEnumerable<AIMessage>? history = null,
        IReadOnlyList<AIFunctionDefinition>? functions = null,
        bool jsonMode = false)
    {
        var messages = new List<AIMessage>();

        var systemPrompt = context.Configuration.SystemPrompt ?? DefaultSystemPrompt;
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(AIMessage.System(systemPrompt));
        }

        if (history is not null)
        {
            messages.AddRange(history);
        }

        messages.Add(AIMessage.User(prompt));

        var request = new AIRequest
        {
            Messages = messages,
            Model = context.Configuration.Model,
            Temperature = context.Configuration.Temperature,
            MaxTokens = context.Configuration.MaxTokens,
            Functions = functions,
            JsonMode = jsonMode,
            TenantId = context.TenantId,
            AgentId = context.AgentId,
            CorrelationId = context.CorrelationId
        };

        return await Ai(context).GenerateAsync(request, context.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>Instructions prepended when the configuration does not supply its own.</summary>
    protected virtual string DefaultSystemPrompt =>
        $"You are {AgentName}, an enterprise assistant. Answer accurately and concisely. " +
        "If the supplied context does not contain the answer, say so rather than guessing.";

    /// <summary>Stores a value in the agent's working memory when memory is enabled.</summary>
    protected async Task RememberAsync(AgentContext context, string key, string value, TimeSpan? ttl = null)
    {
        if (!context.Configuration.MemoryEnabled || Memory is null)
        {
            return;
        }

        await Memory.RememberAsync(context.AgentId, key, value, ttl, context.ConversationId, context.CancellationToken)
            .ConfigureAwait(false);
    }

    protected async Task<string?> RecallAsync(AgentContext context, string key)
    {
        if (!context.Configuration.MemoryEnabled || Memory is null)
        {
            return null;
        }

        return await Memory.RecallAsync(context.AgentId, key, context.ConversationId, context.CancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Parses the model's answer as <typeparamref name="T"/>. Tolerates the
    /// common case of a JSON object wrapped in a fenced code block.
    /// </summary>
    protected static T? ParseJson<T>(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        var text = content.Trim();

        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && lastFence > firstNewline)
            {
                text = text[(firstNewline + 1)..lastFence].Trim();
            }
        }

        try
        {
            return text.FromJson<T>();
        }
        catch (System.Text.Json.JsonException)
        {
            return default;
        }
    }

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
