# Architecture Overview

*Layering, dependency rules, and how a request travels through the system.*

## Purpose of this document

This part explains the shape of the solution: which projects exist, what each is
allowed to depend on, and the path a single request takes from HTTP to database
and back. Read it first — every other part assumes these boundaries.

## The layers

The solution follows Clean Architecture. Dependencies point inwards only: an
inner layer never references an outer one.

| Project | Depends on | Contains |
| --- | --- | --- |
| `AgentSystem.SharedKernel` | nothing | Result envelope, guards, permission and role constants, ambient context abstractions, paging, masking |
| `AgentSystem.Domain` | SharedKernel | Entities, value objects, aggregates, domain events, specifications, repository contracts |
| `AgentSystem.Application` | Domain | Agent runtime, execution pipeline, CQRS use cases, DTOs, validators, service contracts |
| `AgentSystem.Infrastructure` | Application | EF Core persistence, AI providers, caching, messaging, security, file and vector stores |
| `AgentSystem.API` | Infrastructure | Controllers, middleware, authentication, SignalR hub, health checks, composition root |

The rule that matters: **Domain and Application declare interfaces;
Infrastructure implements them.** `IAIService`, `IVectorStore`, `ICacheService`
and `IRepository<T>` all live inwards of the code that satisfies them, so a
provider can be replaced without touching business logic.

### Why the Shared Kernel is separate

Constants such as permission strings are needed by the Domain (to raise a
`PermissionDeniedException`), the Application (to declare what a capability
requires) and the API (to build authorisation policies). Putting them in the
Domain would force the API to depend on the Domain for a string constant. A
small, dependency-free kernel avoids that.

## Request flow

A typical authenticated call to execute an agent:

```text
HTTP request
  → SecurityHeadersMiddleware        adds hardening headers
  → CorrelationIdMiddleware          establishes or honours X-Correlation-Id
  → ExceptionHandlingMiddleware      converts exceptions to RFC 7807 problems
  → Authentication                   JWT bearer or X-Api-Key
  → TenantResolutionMiddleware       binds the ambient tenant
  → RateLimitingMiddleware           sliding-window ceiling per tenant
  → Authorization                    permission policy check
  → AgentsController.Execute
      → MediatR pipeline behaviours   logging → performance → authorisation
                                      → validation → caching → transaction
      → ExecuteAgentHandler
          → IAgentRuntime
              → agent execution pipeline (10 middleware stages)
                  → BaseAgent capability method
                      → IAIService (resilient decorator → provider)
                      → repositories → EF Core → database
  ← Result<T> mapped to a status code by ApiControllerBase
```

Two distinct pipelines are involved and they are easy to confuse:

* **MediatR behaviours** wrap a *use case*. They apply to every command and
  query, including ones that never touch an agent.
* **Agent middleware** wraps an *agent capability*. It applies only inside
  `IAgentRuntime`, and knows about capabilities, agent configuration and
  provider failover.

Part 2 covers the agent pipeline in detail.

## Aggregates and consistency

Each aggregate root is a transactional boundary. Only roots have repositories;
child entities are reached through their root.

| Aggregate root | Owns | Notable invariants |
| --- | --- | --- |
| `Agent` | capabilities, data sources, executions | state machine, unique capability names, disabled agents cannot execute |
| `Conversation` | messages | append-only ordering, closed conversations reject new messages |
| `Document` | chunks | re-ingest starts a new version and discards prior chunks |
| `User` | role assignments, permission overrides | lockout after repeated failures, denials beat grants |
| `Tenant` | settings | spend cannot exceed the configured budget |
| `WakalaContract` | terms, transactions | status machine, terms locked after review, balance cannot go negative |
| `SupportTicket` | notes | status machine, SLA derived from priority |
| `WebhookSubscription` | deliveries | circuit opens after consecutive failures |

Cross-aggregate work is coordinated with domain events rather than by loading
two roots and mutating both, which would put the consistency boundary in the
wrong place.

## Domain events and the outbox

Aggregates raise events; they do not publish them. Publication is handled by the
persistence layer:

1. `OutboxInterceptor` runs during `SaveChanges` and writes each raised event to
   the `OutboxMessages` table **inside the same transaction** as the state change.
2. `UnitOfWork.SaveChangesAsync` then publishes the events to in-process MediatR
   handlers, after the write has succeeded.
3. `OutboxRelay`, a background service, drains the table onto the message bus and
   the webhook dispatcher.

This gives at-least-once delivery without a distributed transaction. An event can
never be published for a transaction that rolled back, nor lost for one that
committed. Consumers must be idempotent, because a crash between publishing and
marking the row processed replays the event.

## Multi-tenancy

Every tenant-scoped entity implements `ITenantScoped`, and
`ApplicationDbContext` installs a global query filter for it. A query that
forgets to filter by tenant returns nothing rather than another tenant's rows.

The ambient tenant comes from the `tenant_id` claim. The `X-Tenant-Id` header is
honoured **only** for callers holding `admin.system.configure`, so a normal user
cannot address another tenant by asking. Background jobs that legitimately span
tenants call `ITenantContext.SuppressTenantFilter()`, which is scoped to a
`using` block so the suppression cannot leak.

## Error handling

Two mechanisms, used deliberately:

* **`Result` / `Result<T>`** for expected outcomes — not found, conflict,
  permission denied. These are values, not exceptions, so the happy path stays
  cheap and handlers stay testable. `ApiControllerBase.FromResult` maps
  `ErrorType` onto a status code.
* **Exceptions** for genuinely exceptional conditions. `DomainException` and its
  subclasses carry a stable `Code`; `ExceptionHandlingMiddleware` maps them to
  4xx problems and everything else to a 500 whose body contains only the
  correlation id.

## Customising the architecture

### Adding a new bounded area

1. Add the aggregate under `Domain/Entities/<Area>/`, deriving from
   `AggregateRoot`.
2. Declare its repository contract in `Domain/Interfaces/Repositories.cs`.
3. Add an `IEntityTypeConfiguration<T>` in
   `Infrastructure/Persistence/Configurations/` — it is discovered automatically
   by `ApplyConfigurationsFromAssembly`.
4. Implement the repository in `Infrastructure/Persistence/Repositories/` and
   register it in `InfrastructureServiceCollectionExtensions.AddPersistence`.
5. Add use cases under `Application/UseCases/<Area>/`; MediatR discovers handlers
   by assembly scan, so no registration is needed.

### Replacing a layer implementation

Because the contracts live inwards, substitution is a single registration
change. To swap local file storage for S3, implement `IFileStorage` and register
it before `AddInfrastructure` runs — every `TryAdd` call respects an existing
registration:

```csharp
builder.Services.AddSingleton<IFileStorage, S3FileStorage>();
builder.Services.AddInfrastructure(builder.Configuration);
```

### Changing the layer boundaries

If you add a project, keep the dependency direction. A quick check that the rule
still holds:

```bash
dotnet list src/AgentSystem.Domain/AgentSystem.Domain.csproj reference
```

The Domain project must never list Application, Infrastructure or API.
