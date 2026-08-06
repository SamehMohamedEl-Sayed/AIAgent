using System.Diagnostics;
using System.Runtime.CompilerServices;
using AgentSystem.Application.Agents.Pipeline;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Results;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents;

/// <summary>
/// The seam between the CQRS layer and the agent world: loads the definition,
/// assembles the <see cref="AgentContext"/>, runs the pipeline, and writes the
/// execution record back to the aggregate.
/// </summary>
public interface IAgentRuntime
{
    Task<Result<AgentExecutionResult>> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Streams a conversational capability token by token.</summary>
    IAsyncEnumerable<AIResponse> StreamAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Runs the same capability over many argument sets, bounded by <paramref name="maxDegreeOfParallelism"/>.</summary>
    Task<IReadOnlyList<AgentExecutionResult>> ExecuteBatchAsync(
        IEnumerable<AgentExecutionRequest> requests,
        int maxDegreeOfParallelism = 4,
        CancellationToken cancellationToken = default);

    /// <summary>Agent-to-agent call. The caller's permissions are carried over unchanged.</summary>
    Task<Result<AgentExecutionResult>> SendToAgentAsync(Guid fromAgentId, AgentExecutionRequest request, CancellationToken cancellationToken = default);
}

public sealed class AgentRuntime : IAgentRuntime
{
    private readonly IAgentRepository _agents;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAgentFactory _factory;
    private readonly IAgentRegistry _registry;
    private readonly IAgentPipeline _pipeline;
    private readonly IAIProviderFactory _providers;
    private readonly IPermissionEvaluator _permissions;
    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationContext _correlation;
    private readonly IServiceProvider _services;
    private readonly ILogger<AgentRuntime> _logger;

    public AgentRuntime(
        IAgentRepository agents,
        IUnitOfWork unitOfWork,
        IAgentFactory factory,
        IAgentRegistry registry,
        IAgentPipeline pipeline,
        IAIProviderFactory providers,
        IPermissionEvaluator permissions,
        ICurrentUser currentUser,
        ICorrelationContext correlation,
        IServiceProvider services,
        ILogger<AgentRuntime> logger)
    {
        _agents = agents;
        _unitOfWork = unitOfWork;
        _factory = factory;
        _registry = registry;
        _pipeline = pipeline;
        _providers = providers;
        _permissions = permissions;
        _currentUser = currentUser;
        _correlation = correlation;
        _services = services;
        _logger = logger;
    }

    public async Task<Result<AgentExecutionResult>> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default)
    {
        var definition = await _agents.GetWithCapabilitiesAsync(request.AgentId, cancellationToken).ConfigureAwait(false);
        if (definition is null)
        {
            return Result.Failure<AgentExecutionResult>(Error.NotFound("agent.not_found", $"Agent '{request.AgentId}' was not found."));
        }

        if (!definition.IsEnabled)
        {
            return Result.Failure<AgentExecutionResult>(Error.Conflict("agent.disabled", $"Agent '{definition.Name}' is disabled."));
        }

        var runtime = _registry.GetAgent(definition.Id);
        if (runtime is null)
        {
            runtime = _factory.Create(definition);
            _registry.RegisterAgent(definition.Id, runtime);
        }

        var context = await BuildContextAsync(definition, request, cancellationToken).ConfigureAwait(false);

        // Expose the capability's cache and schema metadata to the middlewares,
        // which cannot see the agent's private capability table.
        if (runtime.Capabilities.TryGetValue(request.Capability, out var descriptor))
        {
            context.SetItem("capability.cacheable", descriptor.Cacheable);
            context.SetItem("capability.cacheSeconds", descriptor.CacheSeconds);
            context.SetItem("capability.inputSchema", descriptor.InputSchema);
        }

        var execution = definition.BeginExecution(request.Capability, request.ArgumentsJson, _currentUser.UserId, context.CorrelationId);
        var stopwatch = Stopwatch.StartNew();

        AgentExecutionResult result;
        try
        {
            using var timeout = CreateTimeoutScope(definition, request, cancellationToken);
            var scopedContext = timeout.Token == cancellationToken
                ? context
                : CloneWithToken(context, timeout.Token);

            result = await _pipeline.ExecuteAsync(runtime, request, scopedContext).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            execution.TimeOut();
            definition.FailExecution(execution, "execution.timeout", "The execution exceeded its configured timeout.");
            await PersistAsync(definition, cancellationToken).ConfigureAwait(false);

            return Result.Failure<AgentExecutionResult>(
                Error.Unavailable("execution.timeout", $"The agent did not respond within {ResolveTimeout(definition, request)}s."));
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Unhandled failure executing {Capability} on agent {AgentId}", request.Capability, definition.Id);
            definition.FailExecution(execution, "execution.unhandled", ex.Message, fatal: true);
            await PersistAsync(definition, cancellationToken).ConfigureAwait(false);

            return Result.Failure<AgentExecutionResult>(Error.Failure("execution.unhandled", ex.Message));
        }

        stopwatch.Stop();
        execution.AttributeTo(result.ProviderKey ?? definition.Configuration.ProviderKey, result.Model, result.FromCache);

        if (result.Succeeded)
        {
            definition.CompleteExecution(
                execution,
                result.Output,
                new TokenAccounting(result.Usage.PromptTokens, result.Usage.CompletionTokens),
                result.EstimatedCost);
        }
        else
        {
            definition.FailExecution(execution, result.ErrorCode ?? "execution.failed", result.ErrorMessage ?? "Unknown failure.");
        }

        await PersistAsync(definition, cancellationToken).ConfigureAwait(false);

        return Result.Success(result.WithTiming(stopwatch.ElapsedMilliseconds, execution.Id));
    }

    public async IAsyncEnumerable<AIResponse> StreamAsync(
        AgentExecutionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var definition = await _agents.GetByIdAsync(request.AgentId, cancellationToken).ConfigureAwait(false);
        if (definition is null)
        {
            yield return AIResponse.Failure("agent.not_found", $"Agent '{request.AgentId}' was not found.");
            yield break;
        }

        if (!definition.Configuration.StreamingEnabled)
        {
            yield return AIResponse.Failure("agent.streaming_disabled", $"Streaming is disabled for agent '{definition.Name}'.");
            yield break;
        }

        if (!_currentUser.HasPermission(SharedKernel.Constants.Permissions.ExecuteAgent))
        {
            yield return AIResponse.Failure("permission.denied", "The permission 'agent.execute' is required.");
            yield break;
        }

        var messages = new List<AIMessage>();
        var systemPrompt = definition.Configuration.SystemPrompt;
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            messages.Add(AIMessage.System(systemPrompt));
        }

        messages.Add(AIMessage.User(request.Prompt ?? request.ArgumentsJson));

        var aiRequest = new AIRequest
        {
            Messages = messages,
            Model = definition.Configuration.Model,
            Temperature = definition.Configuration.Temperature,
            MaxTokens = definition.Configuration.MaxTokens,
            TenantId = definition.TenantId,
            AgentId = definition.Id,
            CorrelationId = _correlation.CorrelationId
        };

        var provider = _providers.Get(definition.Configuration.ProviderKey);

        await foreach (var chunk in provider.StreamAsync(aiRequest, cancellationToken).ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    public async Task<IReadOnlyList<AgentExecutionResult>> ExecuteBatchAsync(
        IEnumerable<AgentExecutionRequest> requests,
        int maxDegreeOfParallelism = 4,
        CancellationToken cancellationToken = default)
    {
        var items = requests.ToArray();
        var results = new AgentExecutionResult[items.Length];

        // Bounded parallelism keeps a large batch from exhausting provider
        // rate limits or the database connection pool.
        await Parallel.ForEachAsync(
            Enumerable.Range(0, items.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism), CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var outcome = await ExecuteAsync(items[index], token).ConfigureAwait(false);
                results[index] = outcome.IsSuccess
                    ? outcome.Value
                    : AgentExecutionResult.Fail(outcome.Error.Code, outcome.Error.Message);
            }).ConfigureAwait(false);

        return results;
    }

    public async Task<Result<AgentExecutionResult>> SendToAgentAsync(Guid fromAgentId, AgentExecutionRequest request, CancellationToken cancellationToken = default)
    {
        if (fromAgentId == request.AgentId)
        {
            return Result.Failure<AgentExecutionResult>(
                Error.Validation("agent.self_call", "An agent cannot dispatch a message to itself."));
        }

        _logger.LogInformation(
            "Agent-to-agent call {From} -> {To}.{Capability}", fromAgentId, request.AgentId, request.Capability);

        // The callee runs with the *originating caller's* permissions, so an
        // agent cannot escalate privilege by delegating to another agent.
        return await ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentContext> BuildContextAsync(Agent definition, AgentExecutionRequest request, CancellationToken cancellationToken)
    {
        var permissions = _currentUser.UserId is { } userId
            ? await _permissions.GetEffectivePermissionsAsync(userId, cancellationToken).ConfigureAwait(false)
            : (IReadOnlyCollection<string>)[];

        return new AgentContext
        {
            AgentId = definition.Id,
            AgentName = definition.Name,
            TenantId = definition.TenantId,
            UserId = _currentUser.UserId,
            UserName = _currentUser.UserName,
            CorrelationId = _correlation.CorrelationId,
            ConversationId = request.ConversationId,
            Configuration = definition.Configuration,
            CallerPermissions = permissions,
            Services = _services,
            CancellationToken = cancellationToken
        };
    }

    private static AgentContext CloneWithToken(AgentContext source, CancellationToken token)
    {
        var clone = new AgentContext
        {
            AgentId = source.AgentId,
            AgentName = source.AgentName,
            TenantId = source.TenantId,
            UserId = source.UserId,
            UserName = source.UserName,
            CorrelationId = source.CorrelationId,
            ConversationId = source.ConversationId,
            Configuration = source.Configuration,
            CallerPermissions = source.CallerPermissions,
            Services = source.Services,
            CancellationToken = token
        };

        foreach (var item in source.Items)
        {
            clone.SetItem(item.Key, item.Value);
        }

        return clone;
    }

    private static int ResolveTimeout(Agent definition, AgentExecutionRequest request)
        => request.TimeoutSecondsOverride ?? definition.Configuration.TimeoutSeconds;

    private static CancellationTokenSource CreateTimeoutScope(Agent definition, AgentExecutionRequest request, CancellationToken cancellationToken)
    {
        var seconds = ResolveTimeout(definition, request);
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }

    private async Task PersistAsync(Agent definition, CancellationToken cancellationToken)
    {
        _agents.Update(definition);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
