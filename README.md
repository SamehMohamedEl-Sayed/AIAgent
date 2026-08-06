# AgentSystem

Enterprise AI agent platform built on .NET 10 with Clean Architecture, DDD and
CQRS. Agents are defined as data, executed through a middleware pipeline, and
served by pluggable AI providers with offline failover.

## Quick start

```powershell
./scripts/development/setup.ps1
dotnet run --project src/AgentSystem.API
```

Swagger UI is at `/swagger`. The seeded administrator is
`admin@agentsystem.local` / `ChangeMe!123`.

The development profile uses SQLite and an in-memory vector store, so no
container is required. For the full stack:

```bash
docker compose -f docker/docker-compose.yml up -d
```

## Layout

```text
src/
  AgentSystem.SharedKernel     Result, guards, permission constants, ambient context
  AgentSystem.Domain           Aggregates, value objects, domain events, specifications
  AgentSystem.Application      Agent runtime, execution pipeline, CQRS use cases
  AgentSystem.Infrastructure   EF Core, AI providers, caching, messaging, security
  AgentSystem.API              Controllers, middleware, auth, SignalR, health checks
tests/                         133 tests across the four layers
tools/AgentSystem.DocGen       Renders docs/source/*.md to docs/pdf/*.pdf
docs/source                    Technical documentation (Markdown)
docs/pdf                       Generated PDFs, one per part plus a combined volume
docker/  k8s/  scripts/  .github/workflows/
```

Dependencies point inwards only. Domain and Application declare interfaces;
Infrastructure implements them.

## What it does

* **Agents** — `BaseAgent` subclasses declare capabilities as attributed methods;
  a factory resolves stored definitions to runtime instances; a lifecycle manager
  drives a validated state machine.
* **Execution pipeline** — ten ordered middleware stages: logging, performance,
  authentication, authorisation, rate limiting, validation, caching, circuit
  breaker, retry, transformation.
* **AI providers** — Ollama, OpenAI, Claude and a generic HTTP adapter behind one
  interface, with response caching, cross-provider failover and a durable SQLite
  queue for offline operation.
* **Data** — repositories with the specification pattern, plus a uniform provider
  abstraction over SQL, vector (pgvector), Excel, CSV and REST sources.
* **Security** — JWT and API-key authentication, RBAC with role inheritance,
  configuration-driven ABAC policies, AES-256-GCM secrets, sliding-window rate
  limiting, and an interceptor-written audit trail.
* **Integration** — transactional outbox, RabbitMQ or in-memory bus, signed
  webhooks with retries and per-endpoint circuit breakers, SSE and SignalR
  streaming.
* **Observability** — Serilog with masking, OpenTelemetry traces and metrics over
  OTLP, and health endpoints designed so a dependency outage does not restart the
  fleet.

## Shipped agents

| Agent | Purpose |
| --- | --- |
| `WakalaAgent` | Islamic-finance agency contracts: creation, review, term validation, return calculation, reporting, audit trail |
| `CustomerServiceAgent` | Retrieval-grounded support: knowledge-base answers with citations, ticketing, sentiment, escalation |
| `GenericAgent` | Configuration-driven: capabilities declared as prompt templates, no code required |

## Documentation

### For AI coding agents and new contributors

* **`CLAUDE.md`** — project context: layer rules, non-negotiables, known traps,
  definition of done. Read this first.
* **`docs/ai-playbooks/`** — step-by-step recipes for extending the system:
  adding an agent, adding a capability, adding an AI provider, adding a pipeline
  stage, plus a conventions-and-pitfalls reference.

### Reference

Twelve parts in `docs/source/`, generated to PDF in `docs/pdf/`:

1. Architecture Overview
2. Agent System Core
3. AI Provider Integration
4. Data Handling Layer
5. Security and Permissions
6. Agent Implementations
7. Observability and Monitoring
8. DevOps and Deployment
9. Developer Experience and Testing
10. Enterprise Integration
11. Performance Optimization
12. Customization Guide

```bash
dotnet run --project tools/AgentSystem.DocGen
```

## Common commands

```bash
dotnet build AgentSystem.sln
dotnet test
dotnet test --collect:"XPlat Code Coverage"

./scripts/database/manage-migrations.ps1 -Action add -Name MyMigration
./scripts/database/manage-migrations.ps1 -Action bundle

docker build -f docker/Dockerfile -t agentsystem-api:local .
kubectl apply -f k8s/
```

## Configuration essentials

Secrets never belong in `appsettings.json`:

```bash
dotnet user-secrets set "Security:Jwt:SigningKey" "<32+ bytes>" --project src/AgentSystem.API
dotnet user-secrets set "Security:EncryptionKey" "<base64 32 bytes>" --project src/AgentSystem.API
dotnet user-secrets set "AI:Providers:openai:ApiKey" "sk-..." --project src/AgentSystem.API
```

Environment variables use `__` for nesting:
`AI__Providers__openai__ApiKey=sk-...`

See part 12 for the full configuration reference and every extension point.

## Licensing notes

Package versions are pinned in `Directory.Packages.props` for licence reasons as
well as compatibility:

| Package | Pin | Reason |
| --- | --- | --- |
| MediatR | 12.x | 13+ is commercial |
| AutoMapper | 12.x | 13+ is commercial |
| FluentAssertions | 6.x | 8+ is commercial |
| ClosedXML | current | MIT, used instead of EPPlus 5+ which is commercial |
| QuestPDF | current | Community licence — review before commercial distribution |
