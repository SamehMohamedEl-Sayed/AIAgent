# Playbook 04 — Add a pipeline middleware stage

Use this when behaviour must apply to **every** agent execution. If it applies to
one agent, it belongs in that agent; if it applies to every CQRS request
including non-agent ones, it belongs in a MediatR behaviour instead.

## Which pipeline?

| Concern | Mechanism | File |
| --- | --- | --- |
| Every agent execution | `IAgentMiddleware` | `Application/Agents/Pipeline/Middlewares.cs` |
| Every command and query | `IPipelineBehavior<,>` | `Application/Common/Behaviors/PipelineBehaviors.cs` |
| Every HTTP request | ASP.NET middleware | `API/Middleware/Middlewares.cs` |

This playbook covers the first.

## Step 1 — Choose the order

Stages run in ascending `Order`: the lowest number is outermost, so it sees the
request first and the response last.

```text
 10  LoggingMiddleware          observes everything, including rejections
 20  PerformanceMiddleware      timing and metrics
 30  AuthenticationMiddleware   rejects anonymous / tenant-less
 40  AuthorizationMiddleware    coarse permission + ABAC
 50  RateLimitingMiddleware     per-tenant ceiling
 60  ValidationMiddleware       JSON and schema
 70  CachingMiddleware          serves cacheable repeats
 80  CircuitBreakerMiddleware   short-circuits a failing capability
 90  RetryMiddleware            backoff with jitter
100  TransformationMiddleware   normalise in, mask out
       └── the agent itself
```

The built-ins are spaced by ten so a custom stage slots in without renumbering.

Placement rules that matter:

* **Before caching (< 70)** — anything that must run even on a cache hit:
  authorisation, quotas, audit of the attempt.
* **After caching (> 70)** — anything that should be skipped on a cache hit:
  work that costs money or touches a downstream.
* **Inside retry (> 90)** — anything that must re-run on each attempt.
* **Outside the circuit breaker (< 80)** — anything that must run even when the
  circuit is open.

A budget guard belongs at 55: after rate limiting, before validation and caching,
so a cached answer does not consume budget but a rejected caller still gets a
clear error.

## Step 2 — Write the middleware

```csharp
using AgentSystem.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Pipeline;

/// <summary>
/// Refuses execution once a tenant has spent its monthly model budget.
///
/// Placed after rate limiting and before caching: a cached answer costs nothing
/// and should not be blocked, but an over-budget tenant must be told before any
/// provider call is attempted.
/// </summary>
public sealed class BudgetGuardMiddleware(
    ITenantRepository tenants,
    ILogger<BudgetGuardMiddleware> logger) : IAgentMiddleware
{
    public int Order => 55;

    public async Task<AgentExecutionResult> InvokeAsync(
        AgentExecutionRequest request,
        AgentContext context,
        AgentPipelineDelegate next)
    {
        var tenant = await tenants
            .GetByIdAsync(context.TenantId, context.CancellationToken)
            .ConfigureAwait(false);

        if (tenant is { MonthlyTokenBudget: > 0 } &&
            tenant.MonthToDateSpend >= tenant.MonthlyTokenBudget)
        {
            logger.LogWarning(
                "Tenant {TenantId} is over budget ({Spent} of {Budget}); refusing {Capability}",
                context.TenantId, tenant.MonthToDateSpend, tenant.MonthlyTokenBudget, request.Capability);

            return AgentExecutionResult.Fail(
                "budget.exhausted",
                $"The monthly budget of {tenant.MonthlyTokenBudget:0.##} has been spent.");
        }

        return await next(request, context).ConfigureAwait(false);
    }
}
```

### Rules

* **Always call `next`** unless you are deliberately short-circuiting, and return
  a failure result when you do. Silently returning without calling `next` makes
  executions vanish with no explanation.
* **Return, do not throw.** An exception escapes the pipeline and becomes a 500.
  A returned `AgentExecutionResult.Fail` produces a clean, coded error.
* **Pass `context.CancellationToken`** to every await, or the configured timeout
  will not apply to your stage.
* **Do not mutate `AgentExecutionRequest`** — it is a record. Use `with` to
  produce a modified copy, as `TransformationMiddleware` does.
* **Use `context.Items`** to pass data to a later stage. That is how the runtime
  hands `capability.cacheable` to `CachingMiddleware`.

### Choose the error-code prefix carefully

Codes beginning `permission.`, `validation.`, `policy.` or `capability.` are
treated as caller errors and do **not** count towards the circuit breaker.
Anything else is treated as an infrastructure failure and will trip it after five
occurrences. A budget refusal is a caller error but uses `budget.` — if you do
not want it counting towards the circuit, either use one of the four prefixes or
extend `CircuitBreakerMiddleware.IsCircuitWorthy`.

## Step 3 — Register it

`src/AgentSystem.Application/DependencyInjection.cs`:

```csharp
public static IServiceCollection AddAgentPipelineDefaults(this IServiceCollection services)
{
    services.AddScoped<IAgentMiddleware, LoggingMiddleware>();
    // ... existing ...
    services.AddScoped<IAgentMiddleware, BudgetGuardMiddleware>();   // ← add
    return services;
}
```

`AgentPipeline` collects every registered `IAgentMiddleware` and sorts by
`Order`, so the registration position in this method is irrelevant.

Register as `Scoped` — middleware may depend on scoped services such as
repositories.

### Removing a built-in stage

Delete its line, or replace the whole set:

```csharp
services.RemoveAll<IAgentMiddleware>();
services.AddScoped<IAgentMiddleware, LoggingMiddleware>();
services.AddScoped<IAgentMiddleware, MyOnlyOtherStage>();
```

Removing `AuthenticationMiddleware` or `AuthorizationMiddleware` disables the
pipeline's security checks. The API policy and `BaseAgent`'s per-capability check
still apply, but agent-to-agent calls and hub invocations go through the pipeline
only — think carefully before removing either.

## Step 4 — Test

Ordering and short-circuit behaviour are the two things worth testing. The
existing `AgentPipelineTests` shows the pattern:

```csharp
[Fact]
public async Task An_over_budget_tenant_is_refused_without_reaching_the_agent()
{
    var tenants = Substitute.For<ITenantRepository>();
    var tenant = Tenant.Create("T", "t", monthlyTokenBudget: 100m);
    tenant.RecordSpend(100m);
    tenants.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(tenant);

    var agent = new TestAgent(NullLogger.Instance);

    var pipeline = new AgentPipeline(
        [new BudgetGuardMiddleware(tenants, NullLogger<BudgetGuardMiddleware>.Instance)],
        NullLogger<AgentPipeline>.Instance);

    var result = await pipeline.ExecuteAsync(
        agent,
        new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "Echo" },
        BuildContext());

    result.Succeeded.Should().BeFalse();
    result.ErrorCode.Should().Be("budget.exhausted");
    agent.InvocationCount.Should().Be(0, "the agent must not run when the budget is spent");
}
```

The `InvocationCount` assertion is the important one: it proves the stage
short-circuited rather than merely reporting a failure after the work happened.

To verify ordering, use the `RecordingMiddleware` helper already in
`AgentRuntimeTests.cs`.

## Step 5 — Verify

```bash
dotnet build AgentSystem.sln && dotnet test
```

The stage list is exposed at runtime, so you can confirm registration and order
without reading code:

```bash
curl -s http://localhost:5000/api/v1/system/status \
  -H "Authorization: Bearer $TOKEN" | jq '.pipelineStages'
```

Your middleware should appear in the expected position.

## Step 6 — Document

Add a row to the stage table in `docs/source/02-agent-system-core.md`, explain
why it sits where it does, then regenerate the PDFs.

## Checklist

- [ ] chose an `Order` and can justify it relative to caching, retry and the breaker
- [ ] calls `next` on the success path
- [ ] returns `AgentExecutionResult.Fail` instead of throwing
- [ ] passes `context.CancellationToken` to every await
- [ ] does not mutate the request record in place
- [ ] error-code prefix chosen with the circuit breaker in mind
- [ ] registered as `Scoped` in `AddAgentPipelineDefaults`
- [ ] test asserts the agent did **not** run when short-circuited
- [ ] appears in `/api/v1/system/status` `pipelineStages`
- [ ] stage table in the docs updated and PDFs regenerated
