# Agent System Core

*BaseAgent, the factory, the registry, the lifecycle manager, and the ten-stage
execution pipeline.*

## The two halves of an agent

An agent exists in two forms, and keeping them apart is the central idea of this
part.

| | Stored definition | Runtime instance |
| --- | --- | --- |
| Type | `Domain.Entities.Agents.Agent` | `Application.Agents.BaseAgent` |
| Lifetime | rows in the database | one object per execution scope |
| Holds | name, type, configuration, capabilities, execution history | behaviour, capability table, per-request state |
| Changed by | `CreateAgentCommand`, `UpdateAgentCommand` | not persisted |

The definition answers *what an agent is*; the runtime instance answers *what it
does*. `IAgentFactory` turns the first into the second.

## BaseAgent

`BaseAgent` is the class every agent derives from. Subclasses declare
capabilities by decorating methods:

```csharp
[AgentCapability("CalculateReturns",
    Description = "Computes accrued profit as at a date.",
    RequiredPermissions = [Permissions.ViewData],
    Cacheable = true,
    CacheSeconds = 120,
    InputSchema = """{"type":"object","required":["contractId"],
                      "properties":{"contractId":{"type":"string"}}}""")]
public async Task<AgentExecutionResult> CalculateReturnsAsync(
    AgentExecutionRequest request, AgentContext context)
{
    // ...
}
```

Every capability method must have exactly this signature. `BaseAgent` validates
it at discovery time and throws a descriptive `InvalidOperationException` if it
does not match — a wrong signature fails at startup, not on first call.

### Capability discovery

`BaseAgent.Capabilities` reflects over the concrete type once, caches the result,
then calls the overridable `ConfigureCapabilities`. That second step is what
allows `GenericAgent` to add capabilities that come from configuration rather
than from attributed methods.

### Permission enforcement

Before invoking a handler, `BaseAgent.ExecuteAsync` combines the capability's
`RequiredPermissions` with the agent's own `RequiredPermissions` and checks all
of them against `AgentContext.CallerPermissions`. Missing permissions produce
`permission.denied` without the handler running. This is the innermost of three
authorisation checks — the API policy and the pipeline's `AuthorizationMiddleware`
are the other two.

### Helpers available to subclasses

| Member | Purpose |
| --- | --- |
| `AskAsync(context, prompt, history, functions, jsonMode)` | Sends a prompt using the agent's configured provider, model and temperature, prepending the system prompt |
| `Ai(context)` | The resolved `IAIService` for this agent's provider |
| `Service<T>(context)` | Any registered service, resolved from the execution scope |
| `RememberAsync` / `RecallAsync` | Working memory, no-ops when memory is disabled |
| `ParseJson<T>(content)` | Parses a model answer, tolerating a fenced code block |
| `DefaultSystemPrompt` | Overridable instructions used when configuration supplies none |

## AgentContext

One object carries everything an execution needs: identity, tenant, correlation
id, configuration, the caller's resolved permissions, the service provider and
the cancellation token. It also exposes an `Items` dictionary used to pass
information between pipeline stages — for example the runtime writes
`capability.cacheable` there so `CachingMiddleware`, which cannot see the agent's
private capability table, knows whether the result may be cached.

## Factory, registry, lifecycle

### AgentFactory

Resolves a definition to a CLR type in this order:

1. `Agent.ImplementationType`, if a named type is registered;
2. a `Type.GetType` probe, so a plug-in assembly in the output directory works
   without an explicit registration;
3. the type registered against `Agent.Type`.

If none match, creation fails with a message naming the agent and the missing
registration rather than silently substituting a default.

### AgentRegistry

An in-process directory of live instances, keyed by agent id. It exists so one
agent can address another without a database round-trip, and so a warm instance
is reused across executions. `DiscoverAgents` scans assemblies for concrete
`BaseAgent` subclasses and registers them with the factory; a partially loadable
plug-in assembly logs a warning instead of aborting startup.

### AgentLifecycleManager

Drives an agent through its states, keeping the stored definition and the
registry in step.

```text
Idle → Initializing → Ready → Processing → Completed
                        ↓         ↓
                     Paused    Failed / Error
                        ↓         ↓
                     Stopped → Destroyed (terminal)
```

Legal transitions are declared on the `Agent` aggregate, so an illegal move is
rejected by the domain rather than by the manager. `Destroyed` has no outgoing
transitions.

## The execution pipeline

`IAgentPipeline` folds the registered middleware around the agent. Stages run in
ascending `Order`: the lowest number is outermost, so it sees the request first
and the response last.

| Order | Stage | Responsibility |
| --- | --- | --- |
| 10 | `LoggingMiddleware` | Structured log line per execution, secrets masked |
| 20 | `PerformanceMiddleware` | Timing, metrics, slow-execution warning |
| 30 | `AuthenticationMiddleware` | Rejects anonymous or tenant-less executions |
| 40 | `AuthorizationMiddleware` | Coarse permission plus ABAC policy evaluation |
| 50 | `RateLimitingMiddleware` | Per-tenant execution ceiling |
| 60 | `ValidationMiddleware` | JSON well-formedness and capability schema |
| 70 | `CachingMiddleware` | Serves repeat executions of cacheable capabilities |
| 80 | `CircuitBreakerMiddleware` | Short-circuits a persistently failing capability |
| 90 | `RetryMiddleware` | Exponential backoff with full jitter |
| 100 | `TransformationMiddleware` | Normalises input, masks secrets in output |

The gaps of ten are deliberate: a custom stage can be slotted between two
built-ins without renumbering anything.

### Why the order is what it is

* Logging and performance are outermost so they observe everything, including
  rejections.
* Authentication precedes authorisation, which precedes rate limiting — there is
  no point spending a rate-limit token on a request that will be refused.
* Caching sits **outside** the circuit breaker and retry, so a cached hit costs
  nothing even when the downstream is unhealthy.
* Retry sits **inside** the circuit breaker, so a tripped circuit is not retried.
* Transformation is innermost, closest to the agent, where the request is in its
  final shape.

### Retry and circuit-breaker policy

`RetryMiddleware` retries only these codes:

```text
provider.unavailable   provider.timeout   provider.rate_limited
execution.timeout      data.transient
```

A denied permission or a malformed argument fails immediately, because retrying
cannot change the outcome. Backoff is `2^attempt × 200ms` with full jitter,
capped at eight seconds.

`CircuitBreakerMiddleware` counts failures per agent-and-capability, opens after
five consecutive infrastructure failures, and half-opens after thirty seconds to
probe recovery. Permission, validation, policy and capability-not-found errors do
not count towards the circuit — they indicate a caller problem, not a sick
dependency.

## Agent-to-agent messaging and batches

`IAgentRuntime.SendToAgentAsync` lets one agent invoke another. The callee runs
with the **originating caller's** permissions, so delegation cannot be used to
escalate privilege. Self-calls are refused.

`ExecuteBatchAsync` runs the same capability over many argument sets with bounded
parallelism (default four), which keeps a large batch from exhausting provider
rate limits or the connection pool. `ExecuteAgentBatchCommand` caps a batch at
500 items.

## Customising the agent core

### Adding a new agent type

1. Add a member to `AgentType`.
2. Write the class:

```csharp
[AgentType(AgentType.DataAnalysis)]
public sealed class DataAnalysisAgent : BaseAgent
{
    public DataAnalysisAgent(ILogger<DataAnalysisAgent> logger) : base(logger) { }

    public override AgentType AgentType => AgentType.DataAnalysis;

    [AgentCapability("Profile", RequiredPermissions = [Permissions.ViewData])]
    public Task<AgentExecutionResult> ProfileAsync(
        AgentExecutionRequest request, AgentContext context) => /* ... */;
}
```

3. Register it for construction and resolution:

```csharp
services.AddTransient<DataAnalysisAgent>();                       // DI
factory.RegisterAgentType(AgentType.DataAnalysis, typeof(DataAnalysisAgent));
```

`RegisterAgentTypes()` in `Application/DependencyInjection.cs` is where the
built-in mappings live. The `[AgentType]` attribute lets `DiscoverAgents` pick
the class up automatically without constructing it.

### Adding a pipeline stage

Implement `IAgentMiddleware` and register it — the pipeline collects every
registered middleware and orders by `Order`:

```csharp
public sealed class BudgetGuardMiddleware(ITenantRepository tenants) : IAgentMiddleware
{
    // Between rate limiting (50) and validation (60).
    public int Order => 55;

    public async Task<AgentExecutionResult> InvokeAsync(
        AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        var tenant = await tenants.GetByIdAsync(context.TenantId, context.CancellationToken);

        if (tenant is { MonthlyTokenBudget: > 0 } &&
            tenant.MonthToDateSpend >= tenant.MonthlyTokenBudget)
        {
            return AgentExecutionResult.Fail("budget.exhausted", "The monthly budget is spent.");
        }

        return await next(request, context);
    }
}

services.AddScoped<IAgentMiddleware, BudgetGuardMiddleware>();
```

### Removing a stage

Delete its line from `AddAgentPipelineDefaults`, or call
`services.RemoveAll<IAgentMiddleware>()` and register only the stages you want.

### Tuning retry and circuit-breaker behaviour

Retry count comes from the agent's own configuration
(`AgentConfiguration.MaxRetries`), so it is per-agent and changeable at runtime.
The circuit-breaker threshold and break duration are constants on
`CircuitBreakerMiddleware` — change them there, or supply your own middleware if
they need to be configurable per deployment.
