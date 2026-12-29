# Developer Experience and Testing

*Getting productive, the API surface, and the test strategy.*

## Getting started

```powershell
./scripts/development/setup.ps1
```

The script verifies the SDK, generates a JWT signing key and an AES encryption
key into user secrets, restores and builds, and optionally starts the Docker
stack and pulls local models. Then:

```bash
dotnet run --project src/AgentSystem.API
```

Swagger UI is at `/swagger` in development. The seeded administrator is
`admin@agentsystem.local` / `ChangeMe!123` — change it anywhere that is not a
laptop.

Secrets never live in `appsettings.json`:

```bash
dotnet user-secrets set "AI:Providers:openai:ApiKey" "sk-..." --project src/AgentSystem.API
```

## API surface

All endpoints are versioned: `/api/v{version}/...`, with `X-Api-Version` as an
alternative reader. `ReportApiVersions` is on, so responses advertise supported
versions.

| Area | Route | Notable operations |
| --- | --- | --- |
| Auth | `/api/v1/auth` | `login`, `me`, `change-password`, `permissions/{userId}` |
| Agents | `/api/v1/agents` | CRUD, `capabilities`, `executions`, `execute`, `execute/batch`, `stream`, `lifecycle/{action}` |
| Conversations | `/api/v1/conversations` | start, list, get, `messages`, `close` |
| Documents | `/api/v1/documents` | upload, `search`, delete |
| Webhooks | `/api/v1/webhooks` | CRUD, `rotate-secret`, `deliveries` |
| Admin | `/api/v1/admin` | roles, permissions, user role assignment, API keys |
| System | `/api/v1/system` | `status`, `models`, `queue`, `queue/replay`, `connectivity/probe` |
| Hub | `/hubs/agents` | SignalR streaming and notifications |
| Health | `/health`, `/health/live`, `/health/ready` | unauthenticated |

### A worked example

```bash
TOKEN=$(curl -s -X POST http://localhost:5000/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"admin@agentsystem.local","password":"ChangeMe!123"}' | jq -r .accessToken)

# List agents
curl -s http://localhost:5000/api/v1/agents -H "Authorization: Bearer $TOKEN" | jq

# Execute a capability
curl -s -X POST http://localhost:5000/api/v1/agents/$AGENT_ID/execute \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"capability":"CalculateReturns","arguments":{"contractId":"..."}}' | jq

# Stream (server-sent events)
curl -N -X POST http://localhost:5000/api/v1/agents/$AGENT_ID/stream \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"capability":"ChatContinuation","prompt":"Summarise the portfolio."}'
```

### Error contract

Failures are RFC 7807 problem documents:

```json
{
  "type": "https://httpstatuses.io/409",
  "title": "state.invalid_transition",
  "status": 409,
  "detail": "Agent cannot move from 'Destroyed' to 'Ready'.",
  "instance": "/api/v1/agents/3f2a.../lifecycle/Start",
  "code": "state.invalid_transition",
  "correlationId": "b686aea73f0c00bb32807db9dc557700"
}
```

`code` is stable and safe to switch on; `title` and `detail` are for humans.
Validation failures add an `errors` object keyed by property name.

## Test strategy

138 tests across four projects, each with a different job.

| Project | Tests | Scope |
| --- | --- | --- |
| `Domain.Tests` | 47 | Value objects, aggregate invariants, state machines, calculations |
| `Application.Tests` | 18 | Capability discovery, permission enforcement, pipeline ordering, schema validation, chunking |
| `Infrastructure.Tests` | 56 | Crypto, ABAC evaluation, vector search, rate limiting, caching, Excel, persistence |
| `API.Tests` | 12 | Full pipeline through `WebApplicationFactory` |

```bash
dotnet test                                        # everything
dotnet test tests/AgentSystem.Domain.Tests         # one project
dotnet test --filter "FullyQualifiedName~Wakala"   # by name
dotnet test --collect:"XPlat Code Coverage"        # with coverage
```

### What is tested where, and why

**Domain tests use no mocks.** Aggregates have no external dependencies by
design, so a test that needs a mock is a signal that a dependency has leaked into
the domain.

**Persistence tests run against real SQLite in memory**, not the EF in-memory
provider. That matters: the in-memory provider does not enforce unique indexes,
does not apply value converters the same way, and does not translate queries. The
`nvarchar(max)` and `DateTimeOffset` ordering defects in this codebase were both
caught by using a real relational engine.

**API tests boot the actual application** with an in-memory database, background
workers off and a dedicated `Testing` environment. The environment name matters:
it keeps `appsettings.Development.json` — which selects SQLite — out of the
picture, and settings are applied with `UseSetting` so they are present before
service registration reads them.

### Test conventions

Names read as sentences describing behaviour:

```csharp
[Fact]
public void A_withdrawal_beyond_the_invested_balance_is_refused() { }

[Fact]
public void Concurrent_misses_for_one_key_collapse_onto_a_single_factory_call() { }
```

Assertions carry the reason when the expectation is subtle:

```csharp
calls.Should().Be(1, "the stampede guard must serialise concurrent misses");
```

Integration assertions include the response body on failure — otherwise a 500
tells you nothing:

```csharp
private static async Task ShouldHaveStatusAsync(HttpResponseMessage response, HttpStatusCode expected)
{
    if (response.StatusCode == expected) return;
    var body = await response.Content.ReadAsStringAsync();
    response.StatusCode.Should().Be(expected, "the server responded with: {0}", body);
}
```

### Licensing note on test packages

FluentAssertions is pinned to the 6.x line (Apache-2.0); 8.x requires a
commercial licence. The same reasoning pins MediatR to 12.x. Entity-to-DTO
mapping is plain code in `DtoMappings`, so it needs no package. All version pins live in `Directory.Packages.props`.

## Documentation generation

The PDFs in `docs/pdf/` are generated from the Markdown in `docs/source/`:

```bash
dotnet run --project tools/AgentSystem.DocGen
```

Editing a `.md` file and re-running regenerates that part plus the combined
volume. Layout lives in `PdfRenderer.cs`, so the Markdown stays free of
presentation concerns.

## Customising the developer experience

### Adding an endpoint

```csharp
[ApiVersion("1.0")]
public sealed class ReportsController : ApiControllerBase
{
    [HttpGet("portfolio")]
    [RequiresPermission(Permissions.GenerateReport)]
    [ProducesResponseType(typeof(PortfolioDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Portfolio(CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new GetPortfolioQuery(), cancellationToken));
}
```

Deriving from `ApiControllerBase` gives routing, the default authorisation
policy, and `Result` → status-code mapping. Add `[ProducesResponseType]` for each
outcome so the generated OpenAPI document is accurate.

### Adding an API version

```csharp
[ApiVersion("2.0")]
[ApiVersion("1.0", Deprecated = true)]
public sealed class AgentsController : ApiControllerBase { }
```

A Swagger document is generated per version automatically, and deprecated
versions are labelled in their description.

### Adding a use case

Create the request and handler in the same file under `Application/UseCases/`.
MediatR discovers handlers by assembly scan, and FluentValidation discovers
validators the same way — neither needs registration. Implement the marker
interfaces you need:

| Interface | Effect |
| --- | --- |
| `IAuthorizedRequest` | permission enforced by `AuthorizationBehavior` |
| `ITransactionalCommand` | wrapped in an explicit transaction |
| `ICacheableQuery` | result cached by `CachingBehavior` |

### Raising the coverage bar

The CI job prints a coverage summary. To make it a gate, add a threshold check
after `reportgenerator`:

```bash
COVERAGE=$(grep -oP 'Line coverage: \K[0-9.]+' coverage/Summary.txt)
if (( $(echo "$COVERAGE < 80" | bc -l) )); then
  echo "::error::Line coverage $COVERAGE% is below the 80% floor."
  exit 1
fi
```

### Adding load tests

The API is plain HTTP, so k6 or JMeter work directly:

```javascript
import http from 'k6/http';
export const options = { vus: 50, duration: '5m' };

export default function () {
  http.post(`${__ENV.BASE_URL}/api/v1/agents/${__ENV.AGENT_ID}/execute`,
    JSON.stringify({ capability: 'SearchKnowledgeBase', arguments: { query: 'wakala' } }),
    { headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${__ENV.TOKEN}` } });
}
```

Point it at a cacheable capability first to measure the platform, then at a
generation capability to measure the provider.
