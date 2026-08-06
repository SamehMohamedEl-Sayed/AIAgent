# Customization Guide

*Every extension point in one place, ordered from configuration to code.*

## How to think about extending this system

Three levels, in increasing order of cost. Always try the cheapest first.

1. **Configuration** — a JSON or environment change, no rebuild. Providers,
   models, cache lifetimes, ABAC policies, log sinks, rate limits, and even whole
   agents built from prompt templates.
2. **Registration** — one line in the composition root. Replacing an
   implementation of an existing interface: storage, cache, bus, hasher, vector
   store.
3. **Code** — a new class. A new agent type, a new pipeline stage, a new provider
   protocol, a new aggregate.

Almost everything an operator needs is at level 1. Almost everything an
integrator needs is at level 2.

## Configuration reference

| Section | Key settings |
| --- | --- |
| `ConnectionStrings:Default` | primary database |
| `Infrastructure` | `DatabaseProvider`, `FileStorageRoot`, `RedisConnectionString`, `EnableBackgroundWorkers`, `EnableTelemetry`, `MigrateOnStartup`, `SeedOnStartup` |
| `AI` | `DefaultProvider`, `FailoverOrder`, `Providers:*`, `Cache`, `Offline` |
| `VectorStore` | `Provider`, `ConnectionString`, `Dimensions`, `IndexType` |
| `MessageBus` | `Provider`, `ConnectionString`, `ExchangeName`, `DeadLetterExchange` |
| `Security` | `Jwt:*`, `EncryptionKey`, `PasswordIterations`, `DefaultRateLimitPerMinute` |
| `Authorization` | `PermissionCacheSeconds`, `Policies` |
| `Telemetry` | `OtlpEndpoint` |
| `Cors` | `AllowedOrigins` |
| `Serilog` | sinks, levels, enrichers |

Environment variables use `__` for nesting:
`AI__Providers__openai__ApiKey=sk-...`

Precedence, lowest to highest: `appsettings.json` →
`appsettings.{Environment}.json` → environment variables → user secrets
(development) → command line.

## Level 1: configuration only

### Add an AI provider (OpenAI-compatible)

```json
"AI": {
  "Providers": {
    "internal-gateway": {
      "Kind": "Custom",
      "Enabled": true,
      "BaseUrl": "https://ai-gateway.internal",
      "DefaultModel": "mixtral-8x7b",
      "ChatPath": "/openai/v1/chat/completions",
      "EmbeddingsPath": "/openai/v1/embeddings",
      "ModelsPath": "/openai/v1/models",
      "HealthPath": "/healthz",
      "Headers": { "X-Gateway-Tenant": "finance" }
    }
  },
  "FailoverOrder": [ "internal-gateway", "openai", "ollama" ]
}
```

### Build an agent with no code

Create a `Custom` agent whose `implementationType` is `GenericAgent` and declare
capabilities as data:

```http
POST /api/v1/agents
{
  "name": "Policy Explainer",
  "type": "Custom",
  "implementationType": "AgentSystem.Application.Agents.Implementations.GenericAgent",
  "providerKey": "ollama",
  "model": "llama3.1",
  "temperature": 0.3,
  "systemPrompt": "You explain insurance policy clauses in plain language.",
  "extra": {
    "capabilities": [
      {
        "name": "Explain",
        "promptTemplate": "Explain this clause for a {{audience}} audience:\n\n{{clause}}",
        "inputSchema": "{\"type\":\"object\",\"required\":[\"clause\"],\"properties\":{\"clause\":{\"type\":\"string\"},\"audience\":{\"type\":\"string\"}}}",
        "requiredPermissions": ["agent.execute"],
        "cacheable": true,
        "cacheSeconds": 600
      }
    ]
  }
}
```

### Restrict access by attribute

```json
"Authorization": {
  "Policies": [
    {
      "Name": "large-contracts-need-manager",
      "Actions": ["agent.execute:CreateContract"],
      "Conditions": ["contract.amount gt 10000000"],
      "Effect": "Deny",
      "Priority": 5,
      "Reason": "Contracts above 10M require the manager workflow."
    }
  ]
}
```

### Change where logs go

Add a sink to `Serilog:WriteTo`. No code change — Serilog is configured entirely
from configuration.

### Tune an agent at runtime

`PUT /api/v1/agents/{id}` changes model, temperature, token budget, timeout,
retry count, memory window and system prompt without a deployment.

## Level 2: one registration

Every infrastructure service is registered with `TryAdd`, so registering your own
**before** `AddInfrastructure` wins.

```csharp
builder.Services.AddSingleton<IFileStorage, S3FileStorage>();
builder.Services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
builder.Services.AddSingleton<IVectorStore, QdrantVectorStore>();
builder.Services.AddSingleton<IMessageBus, KafkaMessageBus>();
builder.Services.AddSingleton<ICacheService, MyCacheService>();

builder.Services.AddInfrastructure(builder.Configuration);
```

| Interface | Default | Substitute when |
| --- | --- | --- |
| `IFileStorage` | local filesystem | using S3 / Azure Blob |
| `IVectorStore` | in-memory or pgvector | using Qdrant, Milvus, Pinecone |
| `IMessageBus` | in-memory or RabbitMQ | using Kafka, Service Bus, SQS |
| `ICacheService` | memory + Redis | a different caching topology |
| `IPasswordHasher` | PBKDF2 | policy requires Argon2 |
| `ITokenService` | HS256 JWT | using RS256 or an external issuer |
| `IAgentMetrics` | OpenTelemetry | a different metrics stack |
| `IDataProvider` | SQL, Excel, CSV, REST | a new source kind |

## Level 3: new code

### A new agent type

```csharp
[AgentType(AgentType.DataAnalysis)]
public sealed class DataAnalysisAgent(
    IDataProviderFactory dataProviders,
    ILogger<DataAnalysisAgent> logger) : BaseAgent(logger)
{
    public override AgentType AgentType => AgentType.DataAnalysis;

    protected override string DefaultSystemPrompt =>
        "You are a data analyst. State the figures you used and never estimate.";

    [AgentCapability("ProfileDataset",
        Description = "Summarises the shape and quality of a dataset.",
        RequiredPermissions = [Permissions.ViewData],
        InputSchema = """{"type":"object","required":["source","query"],
                          "properties":{"source":{"type":"string"},"query":{"type":"string"}}}""")]
    public async Task<AgentExecutionResult> ProfileDatasetAsync(
        AgentExecutionRequest request, AgentContext context)
    {
        var source = request.Arguments.GetProperty("source").GetString()!;
        var query = request.Arguments.GetProperty("query").GetString()!;

        var rows = (await dataProviders.Get(source)
            .QueryAsync<Dictionary<string, object?>>(query, null, context.CancellationToken))
            .ToArray();

        var response = await AskAsync(context,
            $"Describe this sample of {rows.Length} rows:\n{rows.Take(20).ToJson()}");

        return AgentExecutionResult.Ok(response.Content)
            .WithAttribution(response.ProviderKey, response.Model);
    }
}
```

Register it:

```csharp
services.AddTransient<DataAnalysisAgent>();
factory.RegisterAgentType(AgentType.DataAnalysis, typeof(DataAnalysisAgent));
```

Checklist for a new agent:

- [ ] `[AgentType]` attribute so discovery works without construction
- [ ] every capability declares `RequiredPermissions`
- [ ] every capability declares an `InputSchema`
- [ ] state changes go through an aggregate, never direct SQL
- [ ] `Cacheable` only on side-effect-free capabilities
- [ ] registered for DI **and** mapped in the factory

### A new pipeline stage

```csharp
public sealed class BudgetGuardMiddleware(ITenantRepository tenants) : IAgentMiddleware
{
    public int Order => 55;   // between rate limiting (50) and validation (60)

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

### A new AI provider protocol

Derive from `AiProviderBase`, implement the four abstract members, and add a case
to `AiProviderFactory.Build`. Use `Normalise(ex)` for transport failures so the
retry middleware recognises the error codes. Caching, failover, queueing and
metrics apply automatically.

### A new aggregate

1. `Domain/Entities/<Area>/` — the aggregate, deriving from `AggregateRoot`.
2. `Domain/Events/DomainEvents.cs` — its events.
3. `Domain/Interfaces/Repositories.cs` — its repository contract.
4. `Infrastructure/Persistence/Configurations/` — its EF configuration
   (discovered automatically).
5. `Infrastructure/Persistence/Repositories/` — the implementation, registered in
   `AddPersistence`.
6. `Application/UseCases/<Area>/` — commands and queries (discovered
   automatically).
7. A migration.

### A new permission

```csharp
public const string ApproveDisbursement = "wakala.disbursement.approve";
```

It appears automatically in `Permissions.All` and therefore in the admin API. Add
it to the appropriate `Roles.DefaultPermissions` bundles, then reference it from
`[RequiresPermission]` and `[AgentCapability(RequiredPermissions = ...)]`.

## Common tasks, quick reference

| Task | Where |
| --- | --- |
| Point at a different model | `PUT /api/v1/agents/{id}` or `AI:Providers:*:DefaultModel` |
| Add a knowledge-base document | `POST /api/v1/documents` |
| Grant a user one extra permission | `PUT /api/v1/admin/users/{id}/permissions/{permission}?grant=true` |
| Issue a service credential | `POST /api/v1/admin/api-keys` |
| Notify an external system | `POST /api/v1/webhooks` |
| See why an execution failed | `GET /api/v1/agents/{id}/executions` |
| Check provider reachability | `GET /api/v1/system/status` |
| Retry dead-lettered AI requests | `POST /api/v1/system/queue/replay` |
| Regenerate these documents | `dotnet run --project tools/AgentSystem.DocGen` |

## Anti-patterns to avoid

**Putting business rules in an agent.** If the model can talk the system into an
invalid state, the rule is in the wrong place. Rules belong on aggregates, where
they hold regardless of what the model returned.

**Caching a capability with side effects.** `CachingMiddleware` cannot know that
a handler wrote to the database; a cached hit would silently skip the write.

**Bypassing a global query filter with a manual `Where`.** Use
`IgnoreQueryFilters()` or `IncludeDeleted()` explicitly, so the intent is visible
and the other filter is not silently left applied.

**Blocking on async.** One `.Result` in the request path exhausts the thread pool
under load.

**Adding a high-cardinality metric tag.** Agent id, user id or raw arguments as
tags will overwhelm the metrics backend. Use the name, not the identifier.

**Committing a secret.** Signing keys, encryption keys and API keys belong in
user secrets or a secret store. The system logs a warning when
`Security:EncryptionKey` is missing precisely because the volatile fallback is
unsafe beyond a laptop.
