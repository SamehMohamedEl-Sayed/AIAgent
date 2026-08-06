# Playbook 02 — Add a capability to an existing agent

Adding a capability is usually one method plus one test. There is no
registration step: `BaseAgent` discovers capabilities by reflection the first
time `Capabilities` is read.

## Step 1 — Decide where the logic belongs

Before writing the method, split the work in two:

| Kind of work | Where it goes |
| --- | --- |
| Arithmetic, validation, state transitions, invariants | on the **aggregate** (`src/AgentSystem.Domain/Entities/...`) |
| Orchestration, prompting, formatting the response | in the **capability method** |

This is the single most important decision in this playbook. Put the calculation
on the aggregate and it becomes testable without a model, reusable from a report,
and impossible for a model to circumvent.

The existing `WakalaAgent.CalculateReturnsAsync` is the reference: it does no
arithmetic at all; it calls `contract.CalculateReturns(asOf)` and shapes the
result.

## Step 2 — Add the permission if needed

Reuse an existing one where it fits. A capability that reads data should
generally use `Permissions.ViewData`; one that generates a document,
`Permissions.GenerateReport`. Only add a new permission when an operator would
plausibly want to grant this capability separately from everything else.

If you do add one, follow Step 2 of playbook 01 — declare the constant and add
it to the appropriate role bundles.

## Step 3 — Write the method

```csharp
[AgentCapability("ForecastMaturity",
    Description = "Projects the net profit a contract will have accrued at maturity.",
    RequiredPermissions = [Permissions.GenerateReport],
    Cacheable = true,
    CacheSeconds = 300,
    InputSchema = """
    {
      "type": "object",
      "required": ["contractId"],
      "properties": { "contractId": { "type": "string" } }
    }
    """)]
public async Task<AgentExecutionResult> ForecastMaturityAsync(
    AgentExecutionRequest request, AgentContext context)
{
    if (!TryReadGuid(request, "contractId", out var contractId))
    {
        return AgentExecutionResult.Fail(
            "wakala.contract_id_invalid", "A valid 'contractId' is required.");
    }

    var contract = await _contracts
        .GetWithLedgerAsync(contractId, context.CancellationToken)
        .ConfigureAwait(false);

    if (contract is null)
    {
        return AgentExecutionResult.Fail(
            "wakala.contract_not_found", $"Contract '{contractId}' was not found.");
    }

    // The arithmetic lives on the aggregate.
    var projection = contract.CalculateReturns(contract.MaturityDate);

    return AgentExecutionResult.Data(new
    {
        contract.Reference,
        MaturityDate = contract.MaturityDate.ToString("yyyy-MM-dd"),
        ProjectedGrossProfit = projection.GrossProfit.Amount,
        ProjectedAgencyFee = projection.AgencyFee.Amount,
        ProjectedNetProfit = projection.NetProfit.Amount,
        projection.Basis.Currency
    }, $"At maturity, {contract.Reference} is projected to have accrued {projection.NetProfit}.");
}
```

`WakalaAgent` already has a private `TryReadGuid` helper — reuse it rather than
adding another.

### Signature rules

The method **must** be:

```csharp
Task<AgentExecutionResult> Name(AgentExecutionRequest request, AgentContext context)
```

Any other shape throws at discovery time with a message naming the method. It may
be `public` or `private`; both are discovered.

### Choosing the result factory

| Factory | Use when |
| --- | --- |
| `AgentExecutionResult.Ok(output, dataJson, usage, cost)` | prose answer, optionally with structured data |
| `AgentExecutionResult.Data(value, output)` | structured result; the object is serialised for you |
| `AgentExecutionResult.Fail(code, message)` | any failure |

After a model call, chain `.WithAttribution(response.ProviderKey, response.Model, response.FromCache)`
so the execution record and metrics know which provider served it.

## Step 4 — Decide on caching

Set `Cacheable = true` **only** if the capability:

* has no side effects — no writes, no ticket creation, no state change;
* is deterministic for the same arguments within the cache window.

`CachingMiddleware` keys on tenant + agent + capability + arguments + prompt, so
cross-tenant leakage is not a risk. The risk is skipping work: a cached hit never
reaches your method.

`CacheSeconds` guidance: 120 for figures that move with the ledger, 600 for
lookups, 3600 for classification of immutable text.

## Step 5 — Update the stored definition (optional)

The runtime discovers the capability automatically, so it works immediately. The
stored `AgentCapability` rows exist for discoverability in the admin UI and for
agents whose implementation is not resolvable. If you want the capability listed
there too, add it when the agent is seeded, or call
`agent.AddCapability(name, description, inputSchema, outputSchema, requiredPermissions)`.

`GET /api/v1/agents/{id}/capabilities` reports the **runtime** list when the
factory can construct the agent, and falls back to the stored list otherwise.

## Step 6 — Test

```csharp
[Fact]
public async Task Forecasting_is_refused_without_the_report_permission()
{
    var agent = new WakalaAgent(/* substitutes */);

    var result = await agent.ExecuteAsync(
        new AgentExecutionRequest
        {
            AgentId = Guid.NewGuid(),
            Capability = "ForecastMaturity",
            ArgumentsJson = $$"""{"contractId":"{{Guid.NewGuid()}}"}"""
        },
        BuildContext());                        // no permissions

    result.ErrorCode.Should().Be("permission.denied");
}
```

And test the arithmetic where it lives — in `Domain.Tests`, with no agent and no
model:

```csharp
[Fact]
public void Returns_never_accrue_beyond_maturity()
{
    var contract = ActiveContract();

    var atMaturity = contract.CalculateReturns(new DateOnly(2027, 1, 1));
    var wellAfter  = contract.CalculateReturns(new DateOnly(2030, 1, 1));

    wellAfter.ElapsedDays.Should().Be(atMaturity.ElapsedDays);
}
```

## Step 7 — Verify

```bash
dotnet build AgentSystem.sln
dotnet test
```

```bash
curl -s http://localhost:5000/api/v1/agents/$AGENT_ID/capabilities \
  -H "Authorization: Bearer $TOKEN" | jq '.[].name'

curl -s -X POST http://localhost:5000/api/v1/agents/$AGENT_ID/execute \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"capability":"ForecastMaturity","arguments":{"contractId":"..."}}' | jq
```

To confirm caching is working, call twice and compare `fromCache` in the
response.

## Step 8 — Document

Add a row to the agent's capability table in
`docs/source/06-agent-implementations.md`, then:

```bash
dotnet run --project tools/AgentSystem.DocGen
```

## Checklist

- [ ] calculation lives on the aggregate, not in the capability
- [ ] `RequiredPermissions` set, reusing an existing permission where possible
- [ ] `InputSchema` matches what the method actually reads
- [ ] arguments parsed defensively; failures return a typed code
- [ ] `context.CancellationToken` passed to every await
- [ ] `Cacheable` only if side-effect free
- [ ] `.WithAttribution(...)` after any model call
- [ ] tests: permission refusal, success, bad input
- [ ] aggregate logic tested separately in `Domain.Tests`
- [ ] docs updated and PDFs regenerated
