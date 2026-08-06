# Observability and Monitoring

*Structured logging, OpenTelemetry traces and metrics, health checks and SLOs.*

## Correlation

Every request carries a correlation id. `CorrelationIdMiddleware` honours an
inbound `X-Correlation-Id` so a caller can trace across services, otherwise mints
one from the current trace id. The value is:

* echoed in the response header;
* attached to the log scope, so every line in the request shares it;
* set as a tag on the current activity;
* stored on `AgentExecution`, `AuditEntry`, `SecurityEvent` and outbox rows;
* included in every error response body.

A user reporting a failure can quote one string that reaches the exact request in
logs, traces and the audit trail.

## Logging

Serilog is configured **entirely from `appsettings.json`**, so sinks change
without a code change or redeploy:

```json
"Serilog": {
  "MinimumLevel": {
    "Default": "Information",
    "Override": {
      "Microsoft": "Warning",
      "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
    }
  },
  "WriteTo": [
    { "Name": "Console" },
    { "Name": "File", "Args": { "path": "logs/agentsystem-.log", "rollingInterval": "Day",
                                "retainedFileCountLimit": 31 } },
    { "Name": "Seq", "Args": { "serverUrl": "http://seq:5341" } },
    { "Name": "Elasticsearch", "Args": { "nodeUris": "http://elasticsearch:9200",
                                         "indexFormat": "agentsystem-{0:yyyy.MM.dd}" } }
  ],
  "Enrich": [ "FromLogContext", "WithMachineName", "WithEnvironmentName", "WithThreadId" ]
}
```

Every entry is enriched with application, environment, machine, correlation id
and — where available — tenant and user.

### Sensitive-data masking

`MaskSensitive()` is applied to anything that could carry a secret before it
reaches a sink: bearer tokens, key/password/secret assignments, e-mail addresses
and long digit runs. Agent arguments are masked in `LoggingMiddleware`, agent
output in `TransformationMiddleware`, and audit values in `AuditInterceptor`.

The patterns are deliberately broad. Extend them in
`SharedKernel/Extensions/CommonExtensions.cs` for deployment-specific formats
such as national identifiers.

## Tracing

An `ActivitySource` named `AgentSystem` emits a span per agent execution, tagged
with agent id, agent name, tenant and capability. ASP.NET Core and HttpClient
instrumentation are enabled, so a trace links the inbound request, the agent
execution and the outbound provider call.

Health probes are filtered out of tracing — otherwise they would dominate the
volume at a 10-second probe interval.

Export is OTLP, so any compatible backend works:

```json
"Telemetry": { "OtlpEndpoint": "http://otel-collector:4317" }
```

Leave it empty to disable export while keeping instrumentation active.

## Metrics

The meter is named `AgentSystem`.

| Instrument | Type | Tags |
| --- | --- | --- |
| `agent.execution.duration` | histogram (ms) | agent, capability, outcome |
| `agent.execution.count` | counter | agent, capability, outcome |
| `ai.tokens` | counter | provider, model, direction |
| `ai.cost.estimated` | counter | provider |
| `ai.provider.latency` | histogram (ms) | provider, outcome |
| `cache.access` | counter | cache, result |
| `ratelimit.rejected` | counter | scope |
| `offline.queue.depth` | observable gauge | — |

Tags are low-cardinality by design. Agent *name* is used rather than agent *id*,
and capability rather than arguments — unbounded tag values are what make a
metrics backend fall over.

Runtime instrumentation adds GC, thread-pool and exception counters.

### Useful queries

```promql
# 95th-percentile execution latency by capability
histogram_quantile(0.95,
  sum(rate(agent_execution_duration_bucket[5m])) by (le, capability))

# Failure rate by agent
sum(rate(agent_execution_count{outcome="failure"}[5m])) by (agent)
  / sum(rate(agent_execution_count[5m])) by (agent)

# Estimated spend per hour by provider
sum(rate(ai_cost_estimated[1h])) by (provider) * 3600

# Cache hit ratio
sum(rate(cache_access{result="hit"}[5m])) / sum(rate(cache_access[5m]))
```

## Health checks

Three endpoints, with different jobs.

| Endpoint | Checks | Used by |
| --- | --- | --- |
| `/health/live` | nothing | liveness probe |
| `/health/ready` | dependencies tagged `ready` | readiness probe, load balancer |
| `/health` | everything | dashboards, humans |

**Liveness deliberately checks no dependency.** If it checked the database, a
database blip would fail every pod's liveness probe and the orchestrator would
restart the entire fleet — turning a recoverable outage into a total one.
Readiness gates traffic instead, which is the correct response.

Registered checks:

| Name | Tags | Degraded when | Unhealthy when |
| --- | --- | --- | --- |
| `database` | ready, db | — | context cannot connect |
| `ai-providers` | ready, ai | some providers reachable | none reachable |
| `redis` | ready, cache | — | unreachable |
| `offline-queue` | queue | > 500 pending or any dead-lettered | — |
| `disk-space` | infra | < 512 MB free | — |

Health responses never include exception detail, because the endpoints are
usually unauthenticated. They report that a check failed and direct the reader to
the application log.

## Service level objectives

Suggested starting targets, expressed against the metrics above:

| SLI | SLO | Alert |
| --- | --- | --- |
| API availability | 99.9 % of non-5xx over 30 days | error budget 50 % consumed |
| Execution latency | p95 < 5 s for cached, < 30 s for generation | p95 above target for 10 min |
| Provider availability | ≥ 1 provider reachable 99.95 % | connectivity `Offline` for 2 min |
| Queue backlog | < 100 pending | > 500 pending for 15 min |
| Delivery success | ≥ 99 % of webhooks within 5 retries | any subscription circuit open > 15 min |

`PerformanceMiddleware` already logs a warning above 5,000 ms
(`SlowThresholdMs`), and `PerformanceBehavior` above 2,000 ms for use cases, so
slow paths surface in logs without a dashboard.

## Customising observability

### Adding a metric

Add the instrument to `AgentMetrics`, and the method to `IAgentMetrics` so
callers stay decoupled from the implementation:

```csharp
private readonly Counter<long> _escalations;

_escalations = _meter.CreateCounter<long>(
    "support.escalations", description: "Tickets escalated to a human.");

public void RecordEscalation(string reason)
    => _escalations.Add(1, new TagList { { "reason", reason } });
```

`NullAgentMetrics` must gain a no-op implementation too — it is what keeps
instrumentation calls unconditional at the call site.

### Adding a health check

```csharp
public sealed class MessageBusHealthCheck(IMessageBus bus) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken ct = default)
        => await bus.IsHealthyAsync(ct)
            ? HealthCheckResult.Healthy("The broker is reachable.")
            : HealthCheckResult.Degraded("The broker is unreachable; events are buffered in the outbox.");
}

builder.AddCheck<MessageBusHealthCheck>("message-bus", tags: ["ready", "bus"]);
```

Think carefully about the tag. Tagging `ready` removes the instance from the load
balancer when the check fails — correct for the database, wrong for a broker
whose outage the outbox already absorbs.

### Adding a log sink

Add it to `Serilog:WriteTo` in configuration and add the sink package to
`AgentSystem.API.csproj`. No code change is required, because configuration
drives the whole logging setup.

### Sampling traces

At high volume, sample rather than exporting everything:

```csharp
.WithTracing(tracing => tracing
    .SetSampler(new TraceIdRatioBasedSampler(0.1))   // 10 %
    .AddSource(Telemetry.ActivitySourceName))
```

### Disabling telemetry

```json
"Infrastructure": { "EnableTelemetry": false }
```

This registers `NullAgentMetrics` and skips the OpenTelemetry pipeline entirely —
useful in tests and in constrained environments.
