using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Pipeline;

/// <summary>
/// Builds the middleware chain once per execution by folding the ordered
/// middleware list around the terminal call to the agent.
///
/// Adding a stage is a DI registration: register any <see cref="IAgentMiddleware"/>
/// and it joins the chain at its declared <see cref="IAgentMiddleware.Order"/>.
/// </summary>
public sealed class AgentPipeline : IAgentPipeline
{
    private readonly IReadOnlyList<IAgentMiddleware> _middlewares;
    private readonly ILogger<AgentPipeline> _logger;

    public AgentPipeline(IEnumerable<IAgentMiddleware> middlewares, ILogger<AgentPipeline> logger)
    {
        _middlewares = middlewares.OrderBy(m => m.Order).ToArray();
        _logger = logger;
    }

    public IReadOnlyList<string> Stages => [.. _middlewares.Select(m => m.GetType().Name)];

    public Task<AgentExecutionResult> ExecuteAsync(BaseAgent agent, AgentExecutionRequest request, AgentContext context)
    {
        // Terminal stage: the agent itself.
        AgentPipelineDelegate next = (req, ctx) => agent.ExecuteAsync(req, ctx);

        // Fold in reverse so the lowest Order ends up outermost.
        for (var i = _middlewares.Count - 1; i >= 0; i--)
        {
            var middleware = _middlewares[i];
            var continuation = next;
            next = (req, ctx) => middleware.InvokeAsync(req, ctx, continuation);
        }

        _logger.LogDebug(
            "Executing {Capability} on {AgentName} through {StageCount} pipeline stages",
            request.Capability, agent.AgentName, _middlewares.Count);

        return next(request, context);
    }
}
