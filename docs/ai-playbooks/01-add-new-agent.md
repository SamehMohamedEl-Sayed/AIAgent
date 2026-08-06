# Playbook 01 — Add a new agent

Follow this end to end. Every step is required unless marked optional.

## Step 0 — Decide which option you need

**Option A: no code.** The agent only needs to send prompts, or to query a data
source the platform already supports. Skip to the bottom section "Option A" and
you are done in one HTTP call.

**Option B: code.** The agent must enforce business rules, call repositories,
write to aggregates, or coordinate several services. Continue with Step 1.

If unsure, start with Option A. You can replace it with a coded agent later
without changing the stored definition — only the `implementationType` changes.

---

## Option B — a coded agent

Worked example throughout: a **Compliance agent** that screens a Wakala contract
against sanctions rules.

### Step 1 — Add the enum member

`src/AgentSystem.Domain/Enums/Enums.cs`

```csharp
public enum AgentType
{
    Custom = 0,
    Wakala = 1,
    CustomerService = 2,
    DataAnalysis = 3,
    ReportGeneration = 4,
    WorkflowAutomation = 5,
    Compliance = 6            // ← append; never renumber existing members
}
```

**Append only.** The value is persisted as a string via
`HasConversion<string>()`, but renumbering still breaks any stored integer in
external systems. Adding a member requires no migration.

### Step 2 — Add permissions if the agent needs new ones

`src/AgentSystem.SharedKernel/Constants/SystemConstants.cs`

```csharp
public static class Permissions
{
    // ... existing ...
    public const string ScreenContract = "compliance.contract.screen";
    public const string OverrideScreening = "compliance.screening.override";
}
```

`Permissions.All` is built by reflection, so the new constants appear
automatically in `GET /api/v1/admin/permissions`.

Then add them to the roles that should hold them, in the same file:

```csharp
public static IReadOnlyDictionary<string, string[]> DefaultPermissions { get; } = new Dictionary<string, string[]>
{
    [Admin] = [.. Permissions.All],                       // gets it automatically
    [Manager] = [ /* ... existing ... */, Permissions.ScreenContract ],
    [Auditor] = [ /* ... existing ... */, Permissions.ScreenContract ],
};
```

Reuse an existing permission if one fits. Do not invent a permission per method.

### Step 3 — Write the agent class

Create `src/AgentSystem.Application/Agents/Implementations/ComplianceAgent.cs`.

```csharp
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Implementations;

/// <summary>
/// Screens Wakala contracts against sanctions and exposure rules.
///
/// The model summarises and explains; every decision that changes state goes
/// through the aggregate, so a hallucinated verdict cannot produce an illegal
/// contract status.
/// </summary>
[AgentType(Domain.Enums.AgentType.Compliance)]
public sealed class ComplianceAgent : BaseAgent
{
    private readonly IWakalaContractRepository _contracts;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditService _audit;

    public ComplianceAgent(
        IWakalaContractRepository contracts,
        IUnitOfWork unitOfWork,
        IAuditService audit,
        ILogger<ComplianceAgent> logger)
        : base(logger)
    {
        _contracts = contracts;
        _unitOfWork = unitOfWork;
        _audit = audit;
    }

    public override AgentType AgentType => AgentType.Compliance;

    /// <summary>Held in addition to each capability's own requirements.</summary>
    public override IReadOnlyList<string> RequiredPermissions => [Permissions.ExecuteAgent];

    protected override string DefaultSystemPrompt =>
        "You are a compliance analyst. Assess only the facts supplied. " +
        "Never assert a match you were not given evidence for, and always cite the rule code.";

    [AgentCapability("ScreenContract",
        Description = "Screens a contract's counterparties against the supplied watchlist.",
        RequiredPermissions = [Permissions.ScreenContract],
        InputSchema = """
        {
          "type": "object",
          "required": ["contractId"],
          "properties": {
            "contractId": { "type": "string" },
            "watchlist":  { "type": "array" }
          }
        }
        """)]
    public async Task<AgentExecutionResult> ScreenContractAsync(
        AgentExecutionRequest request, AgentContext context)
    {
        if (!request.Arguments.TryGetProperty("contractId", out var element) ||
            !Guid.TryParse(element.GetString(), out var contractId))
        {
            return AgentExecutionResult.Fail(
                "compliance.contract_id_invalid", "A valid 'contractId' is required.");
        }

        var contract = await _contracts
            .GetWithLedgerAsync(contractId, context.CancellationToken)
            .ConfigureAwait(false);

        if (contract is null)
        {
            return AgentExecutionResult.Fail(
                "compliance.contract_not_found", $"Contract '{contractId}' was not found.");
        }

        // Facts come from the aggregate, so the model cannot invent a figure.
        var prompt = $"""
            Assess this contract for sanctions exposure. List each concern on its own line.
            Finish with a single line "VERDICT: CLEAR" or "VERDICT: REVIEW".

            Reference: {contract.Reference}
            Principal party: {contract.PrincipalName}
            Agent party: {contract.AgentName}
            Principal amount: {contract.Principal}
            Status: {contract.Status}
            """;

        var response = await AskAsync(context, prompt).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            return AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
        }

        var isClear = response.Content.Contains("VERDICT: CLEAR", StringComparison.OrdinalIgnoreCase);

        await _audit.RecordAsync(Domain.Entities.Audit.SecurityEvent.Create(
            "compliance.contract.screened",
            succeeded: true,
            tenantId: context.TenantId,
            userId: context.UserId,
            resource: contract.Reference,
            detail: isClear ? "clear" : "review required",
            correlationId: context.CorrelationId), context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Ok(
                response.Content,
                new { contract.Reference, IsClear = isClear }.ToJson(),
                new TokenUsage(response.Usage.PromptTokens, response.Usage.CompletionTokens),
                response.EstimatedCost)
            .WithAttribution(response.ProviderKey, response.Model, response.FromCache);
    }
}
```

#### The rules this class obeys

| Rule | Where |
| --- | --- |
| `[AgentType(...)]` on the class | lets `DiscoverAgents` register it without constructing it |
| Exact capability signature | `Task<AgentExecutionResult>(AgentExecutionRequest, AgentContext)` — anything else throws at discovery |
| `RequiredPermissions` on every capability | enforced by `BaseAgent` before the method runs |
| `InputSchema` on every capability | enforced by `ValidationMiddleware` |
| Arguments validated defensively | the schema check is best-effort; parse properly anyway |
| `context.CancellationToken` passed to every await | the runtime enforces the configured timeout through it |
| Failures returned, not thrown | `AgentExecutionResult.Fail` with a stable dotted code |
| `.WithAttribution(...)` on model-backed results | populates provider, model and cache flags for metrics and the execution record |

#### Choosing an error code

Use `area.reason` in lower snake case. Codes starting with `permission.`,
`validation.`, `policy.` and `capability.` are treated as caller errors and do
**not** trip the circuit breaker. Anything else counts as an infrastructure
failure. Only these codes are retried:

```text
provider.unavailable  provider.timeout  provider.rate_limited
execution.timeout     data.transient
```

### Step 4 — Register the agent

`src/AgentSystem.Application/DependencyInjection.cs` — two places, both required.

```csharp
public static IServiceCollection AddBuiltInAgents(this IServiceCollection services)
{
    services.AddTransient<WakalaAgent>();
    services.AddTransient<CustomerServiceAgent>();
    services.AddTransient<GenericAgent>();
    services.AddTransient<ComplianceAgent>();          // ← 1. constructible
    return services;
}

public static IServiceProvider RegisterAgentTypes(this IServiceProvider provider)
{
    var factory = provider.GetRequiredService<IAgentFactory>();

    factory.RegisterAgentType(AgentType.Wakala, typeof(WakalaAgent));
    factory.RegisterAgentType(AgentType.CustomerService, typeof(CustomerServiceAgent));
    factory.RegisterAgentType(AgentType.Custom, typeof(GenericAgent));
    factory.RegisterAgentType(AgentType.Compliance, typeof(ComplianceAgent));   // ← 2. resolvable
    // ...
    return provider;
}
```

Miss the first and construction fails with a DI error. Miss the second and
`AgentFactory.Create` throws "No implementation is registered for agent …".

Agents are `Transient`: one instance per execution scope, so per-request state on
the instance is safe.

### Step 5 — Seed a definition (optional but recommended)

`src/AgentSystem.Infrastructure/Persistence/DatabaseSeeder.cs`, inside
`SeedAgentsAsync`:

```csharp
if (!existing.Contains("Compliance Screener", StringComparer.OrdinalIgnoreCase))
{
    agents.Add(Agent.Create(
        tenantId,
        "Compliance Screener",
        AgentType.Compliance,
        AgentConfiguration.Create(
            "ollama", "llama3.1",
            temperature: 0.0d,          // screening should be deterministic
            maxTokens: 2048),
        "Screens Wakala contracts against sanctions rules.",
        requiredPermissions: [Permissions.ExecuteAgent]));
}
```

Keep the guard: seeding runs on every start and must stay idempotent.

### Step 6 — Write tests

Add to `tests/AgentSystem.Application.Tests/`. Copy the `TestAgent` pattern in
`AgentRuntimeTests.cs` — it shows how to build an `AgentContext` without a host.

```csharp
public sealed class ComplianceAgentTests
{
    private static AgentContext BuildContext(params string[] permissions)
        => new()
        {
            AgentId = Guid.NewGuid(),
            AgentName = "Compliance Screener",
            TenantId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            CorrelationId = "test",
            Configuration = AgentConfiguration.Default(),
            CallerPermissions = permissions,
            Services = new ServiceCollection().BuildServiceProvider(),
            CancellationToken = CancellationToken.None
        };

    [Fact]
    public void Capabilities_are_discovered()
    {
        var agent = new ComplianceAgent(
            Substitute.For<IWakalaContractRepository>(),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<IAuditService>(),
            NullLogger<ComplianceAgent>.Instance);

        agent.Capabilities.Keys.Should().Contain("ScreenContract");
    }

    [Fact]
    public async Task Screening_is_refused_without_the_permission()
    {
        var agent = new ComplianceAgent(/* substitutes */);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "ScreenContract" },
            BuildContext());                       // no permissions granted

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be("permission.denied");
    }

    [Fact]
    public async Task A_missing_contract_id_is_rejected_before_any_repository_call()
    {
        var contracts = Substitute.For<IWakalaContractRepository>();
        var agent = new ComplianceAgent(contracts, /* ... */);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest
            {
                AgentId = Guid.NewGuid(), Capability = "ScreenContract", ArgumentsJson = "{}"
            },
            BuildContext(Permissions.ScreenContract));

        result.ErrorCode.Should().Be("compliance.contract_id_invalid");
        await contracts.DidNotReceive().GetWithLedgerAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
```

Minimum coverage for a new agent:

- [ ] capabilities are discovered with the expected names
- [ ] each capability is refused without its permission
- [ ] each capability succeeds with its permission
- [ ] malformed arguments produce a typed failure, not an exception
- [ ] any calculation is tested on the **aggregate**, in `Domain.Tests`, without a model

### Step 7 — Verify

```bash
dotnet build AgentSystem.sln    # zero warnings
dotnet test
```

Then run it end to end:

```bash
dotnet run --project src/AgentSystem.API
```

```bash
TOKEN=$(curl -s -X POST http://localhost:5000/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"admin@agentsystem.local","password":"ChangeMe!123"}' | jq -r .accessToken)

# The seeded agent should be listed
curl -s http://localhost:5000/api/v1/agents -H "Authorization: Bearer $TOKEN" | jq '.items[].name'

# The runtime should report the capability
curl -s http://localhost:5000/api/v1/agents/$AGENT_ID/capabilities \
  -H "Authorization: Bearer $TOKEN" | jq '.[].name'

# Execute it
curl -s -X POST http://localhost:5000/api/v1/agents/$AGENT_ID/execute \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"capability":"ScreenContract","arguments":{"contractId":"..."}}' | jq
```

If `capabilities` returns the *stored* list rather than the runtime list, the
factory could not construct the agent — Step 4 is incomplete.

### Step 8 — Document

Add the agent to `docs/source/06-agent-implementations.md` (capability table,
permissions, any calculation) and regenerate:

```bash
dotnet run --project tools/AgentSystem.DocGen
```

---

## Option A — a configuration-only agent

No code, no deployment. Create a `Custom` agent backed by `GenericAgent` and
declare its capabilities as prompt templates.

```http
POST /api/v1/agents
Authorization: Bearer <token>
Content-Type: application/json

{
  "name": "Policy Explainer",
  "description": "Explains policy clauses in plain language.",
  "type": "Custom",
  "implementationType": "AgentSystem.Application.Agents.Implementations.GenericAgent",
  "providerKey": "ollama",
  "model": "llama3.1",
  "temperature": 0.3,
  "maxTokens": 2048,
  "systemPrompt": "You explain insurance policy clauses in plain language.",
  "requiredPermissions": ["agent.execute"],
  "extra": {
    "capabilities": [
      {
        "name": "Explain",
        "description": "Explains a clause for a given audience.",
        "promptTemplate": "Explain this clause for a {{audience}} audience:\n\n{{clause}}",
        "inputSchema": "{\"type\":\"object\",\"required\":[\"clause\"],\"properties\":{\"clause\":{\"type\":\"string\"},\"audience\":{\"type\":\"string\"}}}",
        "requiredPermissions": ["agent.execute"],
        "jsonOutput": false,
        "cacheable": true,
        "cacheSeconds": 600
      }
    ]
  }
}
```

Notes:

* `implementationType` is **required** for `Custom` agents — the aggregate
  rejects the creation otherwise.
* Template placeholders are `{{argumentName}}`. Unsupplied placeholders render as
  empty rather than being left literal.
* `jsonOutput: true` asks the provider for JSON and returns it in `data` instead
  of `output`.
* Two capabilities always exist regardless of configuration: `Prompt` (free-text)
  and `QueryDataSource` (parameterised query against an attached data source).

To attach a data source at creation time:

```json
"dataSources": [
  { "key": "contracts", "kind": "sql", "connectionRef": "Default", "isReadOnly": true }
]
```

Valid `kind` values are `sql`, `vector`, `excel`, `csv`, `rest`. Adding a new
kind requires extending the allow-list in
`src/AgentSystem.Application/Validators/Validators.cs`.

---

## Common failures and what they mean

| Symptom | Cause |
| --- | --- |
| `No implementation is registered for agent 'X'` | Step 4, second registration missing |
| DI cannot construct the agent | Step 4, first registration missing |
| `Capability 'X' on Y.Z must have the signature …` | wrong method signature — return `Task<AgentExecutionResult>`, take exactly `(AgentExecutionRequest, AgentContext)` |
| `permission.denied` for an admin | the permission is not in any seeded role; add it to `Roles.DefaultPermissions` or grant it per user |
| `agent.custom_requires_implementation` | a `Custom` agent was created without `implementationType` |
| `validation.schema` on a valid call | the `InputSchema` disagrees with the arguments; check `required` |
| Capability runs but is never cached | `Cacheable` not set, or the request set `bypassCache` |
| Executions time out at exactly N seconds | `AgentConfiguration.TimeoutSeconds`; override per call with `timeoutSeconds` |

## Checklist

- [ ] `AgentType` member appended
- [ ] permissions added to `Permissions` and to the right roles
- [ ] class has `[AgentType(...)]` and overrides `AgentType`
- [ ] every capability has `RequiredPermissions` and `InputSchema`
- [ ] every capability parses its arguments defensively
- [ ] state changes go through an aggregate
- [ ] `Cacheable` only on side-effect-free capabilities
- [ ] registered in `AddBuiltInAgents` **and** `RegisterAgentTypes`
- [ ] seeded (optional)
- [ ] tests cover discovery, permission refusal, success, bad input
- [ ] `dotnet build` warning-free, `dotnet test` green
- [ ] verified over HTTP
- [ ] `docs/source/06-agent-implementations.md` updated and PDFs regenerated
