# Agent Implementations

*The Wakala agent, the customer-service agent, and the configuration-driven
generic agent.*

## A shared principle

All three shipped agents follow one rule: **the model drafts, the domain
decides.** An agent may ask a model to summarise, classify or explain, but every
state change goes through an aggregate, so no invariant depends on what the model
returned. A model that hallucinates a contract status cannot produce an illegal
transition — the aggregate rejects it.

## WakalaAgent

A Wakala is an agency contract: a principal appoints an agent to invest capital
for an expected profit rate, against an agency fee.

### Capabilities

| Capability | Permission | Notes |
| --- | --- | --- |
| `CreateContract` | `wakala.contract.create` | Creates in `Draft` with initial terms |
| `ReviewContract` | `wakala.contract.review` | Model-assisted risk review |
| `ValidateTerms` | `wakala.contract.review` | Checks answers against every term rule |
| `CalculateReturns` | `data.view` | Cached 120 s |
| `UpdateWakalaStatus` | `wakala.contract.update_status` | Subject to the status machine |
| `GenerateWakalaReport` | `wakala.report.generate` | Produces an Excel portfolio report |
| `AuditTrail` | `wakala.audit.view` | Change history plus transaction ledger |

### The status machine

```text
Draft → UnderReview → Approved → Active → Matured → Terminated
  ↓          ↓                      ↓
Rejected ← ──┘                  Suspended → Active
```

A contract cannot be activated before its terms are defined, and terms are locked
once it leaves review. Both rules live on the aggregate, not in the agent.

### Return calculation

Simple (non-compounding) actual/365 accrual on the elapsed portion of the tenor:

```text
grossProfit = basis × (expectedProfitRate / 100) × (elapsedDays / 365)
agencyFee   = principal × (agencyFeeRate / 100) × (elapsedDays / 365)
netProfit   = grossProfit − agencyFee
variance    = realisedProfit − netProfit
```

`basis` is the invested balance when there is one, otherwise the principal.
Accrual stops at maturity: a calculation dated after `MaturityDate` returns the
same figures as one dated on it.

`variance` is the number a reviewer actually wants — the gap between what has
been distributed and what has accrued.

### Term validation

Each term carries an optional rule; `ValidateTerms` returns **every** failing
code rather than the first, so a review reports all problems at once.

| Rule | Meaning |
| --- | --- |
| `required` | a non-empty answer |
| `equals:VALUE` | exact, case-insensitive |
| `oneof:A|B|C` | membership |
| `min:N` / `max:N` | numeric bound |
| `regex:PATTERN` | pattern match, 250 ms timeout |

### Where the model is used

Only in `ReviewContract`, and only to narrate. Every figure in the prompt comes
from the aggregate — including the accrued profit — so the review cannot quote a
number the domain did not compute. The agent extracts a machine-readable
`RECOMMENDATION: APPROVE` / `REJECT` line and records the outcome as a security
event.

## CustomerServiceAgent

A retrieval-augmented support agent.

### Capabilities

| Capability | Permission | Notes |
| --- | --- | --- |
| `HandleInquiry` | `support.inquiry.handle` | Grounded answer with citations |
| `SearchKnowledgeBase` | `document.search` | Hybrid search, cached 600 s |
| `CreateSupportTicket` | `support.inquiry.handle` | Links to the conversation |
| `UpdateTicketStatus` | `support.ticket.resolve` | Subject to the status machine |
| `GetTicketHistory` | `data.view` | Sensitive fields withheld |
| `SentimentAnalysis` | `support.inquiry.handle` | Cached 3600 s |
| `ChatContinuation` | `support.inquiry.handle` | Multi-turn using the memory window |
| `EscalateToHuman` | `support.ticket.escalate` | Escalates conversation and ticket |

### Grounding

`HandleInquiry` embeds the question, runs hybrid search with a relevance floor of
0.35, and passes the top passages as numbered `CONTEXT` entries. The system
prompt instructs the model to answer only from those passages and cite the number
it used.

When retrieval returns nothing above the floor, the agent does **not** call the
model at all. It replies:

> I don't have that information — let me escalate this to a colleague.

That is the single most important behaviour in this agent: with no grounding
material, an ungrounded answer is worse than no answer.

### Sensitive-field filtering

`GetTicketHistory` returns `CustomerEmail` and `Resolution` only when the caller
holds `data.view_sensitive`. The rest of the record is returned either way, so a
front-line agent sees the history without the personal data.

### Sentiment and priority

`SentimentAnalysis` asks for JSON on a five-point scale and records it on the
conversation. `SupportTicket.RecordSentiment` raises priority to `High` on a
`VeryNegative` reading, which tightens the SLA deadline automatically.

### SLA defaults

| Priority | Resolution target |
| --- | --- |
| Urgent | 4 hours |
| High | 12 hours |
| Normal | 2 days |
| Low | 5 days |

## GenericAgent

The build-an-agent-without-writing-code path. Capabilities come from the agent's
configuration rather than from attributed methods.

```json
{
  "name": "Policy Explainer",
  "type": "Custom",
  "implementationType": "AgentSystem.Application.Agents.Implementations.GenericAgent",
  "providerKey": "ollama",
  "model": "llama3.1",
  "extra": {
    "capabilities": [
      {
        "name": "Explain",
        "description": "Explains a policy clause in plain language.",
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

Template syntax is `{{argumentName}}`. Placeholders the caller did not supply
render as empty rather than being left literal. Templates are authored by
administrators, not end users, and every surrounding permission check still
applies.

Two capabilities are always present regardless of configuration:

* **`Prompt`** — free-text prompt to the configured model.
* **`QueryDataSource`** — parameterised query against one of the agent's declared
  data sources, so a workflow can be assembled entirely from configuration.

`DataAnalysis`, `ReportGeneration` and `WorkflowAutomation` are mapped to
`GenericAgent` by default, so those agent types work immediately and can be
replaced with bespoke classes later without changing stored definitions.

## Customising the agents

### Adding a capability to a shipped agent

Add an attributed method. No registration is needed — discovery is by reflection:

```csharp
[AgentCapability("ForecastMaturity",
    Description = "Projects the maturity value of a contract.",
    RequiredPermissions = [Permissions.GenerateReport],
    Cacheable = true, CacheSeconds = 300,
    InputSchema = """{"type":"object","required":["contractId"],
                      "properties":{"contractId":{"type":"string"}}}""")]
public async Task<AgentExecutionResult> ForecastMaturityAsync(
    AgentExecutionRequest request, AgentContext context)
{
    var contract = await _contracts.GetWithLedgerAsync(contractId, context.CancellationToken);
    var projection = contract.CalculateReturns(contract.MaturityDate);

    return AgentExecutionResult.Data(new
    {
        contract.Reference,
        ProjectedNetProfit = projection.NetProfit.Amount
    });
}
```

Put the arithmetic on the aggregate, not in the agent — that is what keeps it
testable without a model and reusable from a report.

### Changing an agent's system prompt

Three levels of precedence, highest first:

1. `AgentConfiguration.SystemPrompt`, editable at runtime via `PUT /api/v1/agents/{id}`
2. the agent class's `DefaultSystemPrompt` override
3. `BaseAgent.DefaultSystemPrompt`

Changing the stored configuration needs no deployment.

### Tuning retrieval

`CustomerServiceAgent` exposes two constants:

```csharp
private const double RelevanceFloor = 0.35d;   // below this a passage is ignored
private const int RetrievedPassages = 6;       // passages given to the model
```

Raise the floor if answers cite marginal passages; raise the passage count if the
model lacks context, at the cost of prompt tokens.

### Changing SLA targets

`SupportTicket.SlaFor` maps priority to a duration. To make it per-tenant, read
the value from `Tenant.Settings` and pass it into `Create` and `Reprioritise`
instead of using the static default.

### Swapping the implementation of a built-in agent type

```csharp
factory.RegisterAgentType(AgentType.CustomerService, typeof(MyCustomerServiceAgent));
```

Stored definitions of that type immediately resolve to the new class. To migrate
one agent at a time instead, set that agent's `ImplementationType` to the new
class's full name and leave the type mapping alone.
