namespace AgentSystem.Application.Agents.Pipeline;

/// <summary>Continuation passed to each middleware.</summary>
public delegate Task<AgentExecutionResult> AgentPipelineDelegate(AgentExecutionRequest request, AgentContext context);

/// <summary>
/// One stage of the agent execution pipeline. Middlewares run in ascending
/// <see cref="Order"/>: the lowest number is outermost, so it sees the request
/// first and the response last.
/// </summary>
public interface IAgentMiddleware
{
    /// <summary>
    /// Lower runs earlier. The built-in stages leave gaps of 10 so custom
    /// middleware can be slotted between them without renumbering.
    /// </summary>
    int Order { get; }

    Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next);
}

/// <summary>
/// Composes the middleware chain around the agent itself and runs it.
/// </summary>
public interface IAgentPipeline
{
    Task<AgentExecutionResult> ExecuteAsync(BaseAgent agent, AgentExecutionRequest request, AgentContext context);

    /// <summary>Ordered names of the stages in the chain - useful for diagnostics endpoints.</summary>
    IReadOnlyList<string> Stages { get; }
}

/// <summary>Canonical order values for the built-in stages.</summary>
public static class MiddlewareOrder
{
    public const int Logging = 10;
    public const int Performance = 20;
    public const int Authentication = 30;
    public const int Authorization = 40;
    public const int RateLimiting = 50;
    public const int Validation = 60;
    public const int Caching = 70;
    public const int CircuitBreaker = 80;
    public const int Retry = 90;
    public const int Transformation = 100;
}
