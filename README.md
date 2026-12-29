# AgentSystem

[![build](https://github.com/SamehMohamedEl-Sayed/AIAgent/actions/workflows/build.yaml/badge.svg)](https://github.com/SamehMohamedEl-Sayed/AIAgent/actions/workflows/build.yaml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

A backend platform for running AI agents inside .NET systems, built with Clean
Architecture, Domain-Driven Design and CQRS.

Calling a language model is easy. Letting one act inside a business system is
harder: it needs permissions, audit, tenant isolation, cost control and a plan for
when the AI provider is down. AgentSystem treats those as part of the platform, so
each agent only contains its own logic.

## Contents

- [How it works](#how-it-works)
- [Quick start](#quick-start)
- [Example](#example)
- [What is included](#what-is-included)
- [Design decisions](#design-decisions)
- [Project layout](#project-layout)
- [Configuration](#configuration)
- [Documentation](#documentation)
- [Project status](#project-status)

## How it works

```mermaid
flowchart LR
    Client --> API["API<br/>auth, tenancy, rate limits"]
    API --> CQRS["Use cases<br/>CQRS with MediatR"]
    CQRS --> Pipeline["Agent pipeline<br/>10 middleware stages"]
    Pipeline --> Agent["Agent capability"]
    Agent --> AI["Resilient AI service<br/>cache and failover"]
    Agent --> Domain["Domain aggregates"]
    AI --> Providers["Ollama, OpenAI, Claude,<br/>custom HTTP"]
    AI -. offline .-> Queue[("Durable queue")]
    Domain --> DB[("Database and outbox")]
    DB --> Bus["RabbitMQ and webhooks"]
```

Business rules live on the domain aggregates, not in the agents. A model can
suggest an action, but the aggregate decides whether it is allowed.

## Quick start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). The development
profile uses SQLite and an in-memory vector store, so no containers are required.

```powershell
git clone https://github.com/SamehMohamedEl-Sayed/AIAgent.git
cd AIAgent
./scripts/development/setup.ps1 -SkipDocker -SkipModels
dotnet run --project src/AgentSystem.API
```

Open `http://localhost:60146/swagger` and sign in with the development-only account
`admin@agentsystem.local` / `ChangeMe!123`.

AI answers need a provider. Run the setup script without `-SkipModels` to use local
Ollama models, or add an OpenAI or Claude key as shown in
[Configuration](#configuration).

For the full stack with SQL Server, PostgreSQL, Redis and RabbitMQ:

```bash
docker compose -f docker/docker-compose.yml up -d
```

## Example

Sign in and list the agents. Responses use camelCase JSON:

```bash
TOKEN=$(curl -sk https://localhost:60145/api/v1/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"admin@agentsystem.local","password":"ChangeMe!123"}' | jq -r .accessToken)

curl -sk https://localhost:60145/api/v1/agents -H "Authorization: Bearer $TOKEN"
```

Then run one capability of an agent:

```bash
curl -sk https://localhost:60145/api/v1/agents/<agent-id>/execute \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"capability":"CalculateReturns","arguments":{"contractId":"<contract-id>"}}'
```

## What is included

| Agent | Purpose |
| --- | --- |
| `WakalaAgent` | Wakala (Islamic-finance agency) contracts: creation, review, term validation, return calculation, reporting |
| `CustomerServiceAgent` | Support answers with citations from a knowledge base, ticketing, sentiment and escalation |
| `GenericAgent` | New agents defined by configuration and prompt templates, without code |

| Area | Features |
| --- | --- |
| Execution | Logging, performance, authentication, authorisation, rate limiting, validation, caching, circuit breaker, retry and transformation stages |
| AI providers | One interface for every provider, response caching, failover, and a durable offline queue |
| Data | EF Core with specifications; SQL, pgvector, Excel, CSV and REST sources |
| Security | JWT and API keys, role inheritance, attribute-based policies, AES-256-GCM secrets, audit trail |
| Integration | Transactional outbox, RabbitMQ, signed webhooks, SSE and SignalR streaming |
| Observability | Serilog with masking, OpenTelemetry traces and metrics, separate live and ready health checks |

## Design decisions

| Decision | Why |
| --- | --- |
| Agents are data, not only classes | A new agent can be added by configuration, without a deployment |
| Transactional outbox instead of direct publishing | An event is never sent for a rolled-back change, nor lost for a committed one |
| Two pipelines | MediatR behaviours wrap every use case; agent middleware wraps only AI capabilities |
| Tenant filter in the `DbContext` | A query that forgets its tenant returns nothing instead of another tenant's rows |
| Hand-written DTO mapping | A renamed property fails the build instead of disappearing from the API |

The [architecture overview](docs/source/01-architecture-overview.md) explains the
trade-offs in detail.

## Project layout

```text
src/
  AgentSystem.SharedKernel     Result type, guards, permissions, ambient context
  AgentSystem.Domain           Aggregates, value objects, domain events
  AgentSystem.Application      Agent runtime, pipeline, use cases
  AgentSystem.Infrastructure   EF Core, AI providers, cache, messaging, security
  AgentSystem.API              Controllers, middleware, SignalR, health checks
tests/                         138 tests across the four layers
tools/AgentSystem.DocGen       Renders the documentation to PDF
docs/                          Technical documentation and playbooks
docker/  k8s/  scripts/        Containers, Kubernetes manifests, automation
```

Dependencies point inwards only: Domain and Application declare interfaces, and
Infrastructure implements them.

```bash
dotnet build AgentSystem.sln
dotnet test
```

## Configuration

Keep secrets out of `appsettings.json`. In development, use user secrets:

```bash
dotnet user-secrets set "AI:Providers:openai:ApiKey" "<key>" --project src/AgentSystem.API
dotnet user-secrets set "AI:Providers:claude:ApiKey" "<key>" --project src/AgentSystem.API
```

In containers, use environment variables with `__` for nesting, such as
`AI__Providers__openai__ApiKey`. The
[customization guide](docs/source/12-customization-guide.md) lists every setting.

## Documentation

| Topic | Topic |
| --- | --- |
| [1. Architecture overview](docs/source/01-architecture-overview.md) | [7. Observability and monitoring](docs/source/07-observability-and-monitoring.md) |
| [2. Agent system core](docs/source/02-agent-system-core.md) | [8. DevOps and deployment](docs/source/08-devops-and-deployment.md) |
| [3. AI provider integration](docs/source/03-ai-provider-integration.md) | [9. Developer experience and testing](docs/source/09-developer-experience-and-testing.md) |
| [4. Data handling layer](docs/source/04-data-handling-layer.md) | [10. Enterprise integration](docs/source/10-enterprise-integration.md) |
| [5. Security and permissions](docs/source/05-security-and-permissions.md) | [11. Performance optimization](docs/source/11-performance-optimization.md) |
| [6. Agent implementations](docs/source/06-agent-implementations.md) | [12. Customization guide](docs/source/12-customization-guide.md) |

To extend the system, start with the [playbooks](docs/ai-playbooks/README.md):
step-by-step recipes for adding an agent, a capability, an AI provider or a
pipeline stage.

## Project status

This is a reference implementation. The build, tests, dependency audit, CodeQL and
image scan run on every push. The deployment workflow is a template: start it by
hand after you connect your own Kubernetes cluster.

Contributions are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md), and report
security issues as described in [SECURITY.md](SECURITY.md).

## License

Released under the [MIT License](LICENSE). Some packages are pinned for licence
reasons: MediatR to 12.x and FluentAssertions to 6.x, because later versions are
commercial. QuestPDF, used only to generate the PDFs, has its own community licence.
