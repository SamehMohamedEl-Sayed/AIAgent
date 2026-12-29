# CLAUDE.md — project context for AI coding agents

Read this before changing anything in this repository. It states the rules that
are not obvious from the code, and points to step-by-step playbooks for the
common tasks.

## What this project is

`AgentSystem` — an enterprise AI agent platform on .NET 10. Agents are defined as
data, executed through a middleware pipeline, and served by pluggable AI
providers with offline failover.

## Commands

```bash
dotnet build AgentSystem.sln                       # must be warning-free
dotnet test                                        # 138 tests, all must pass
dotnet test tests/AgentSystem.Domain.Tests         # one project
dotnet test --filter "FullyQualifiedName~Wakala"   # by name
dotnet run --project src/AgentSystem.API           # SQLite + in-memory vectors
dotnet run --project tools/AgentSystem.DocGen      # regenerate docs/pdf/*.pdf

./scripts/database/manage-migrations.ps1 -Action add -Name MyMigration
```

Seeded administrator in development: `admin@agentsystem.local` / `ChangeMe!123`.

## Playbooks

Task-specific instructions live in `docs/ai-playbooks/`. Open the matching one
**before** writing code:

| Task | Playbook |
| --- | --- |
| Add a new agent type | `01-add-new-agent.md` |
| Add a capability to an existing agent | `02-add-capability-to-existing-agent.md` |
| Add or replace an AI provider | `03-add-ai-provider.md` |
| Add a pipeline middleware stage | `04-add-pipeline-middleware.md` |
| Anything else | `05-conventions-and-pitfalls.md` first |

Human-facing documentation is in `docs/source/` (twelve parts, rendered to
`docs/pdf/`). The playbooks are the operational version of the same material.

## Layer rules — do not violate

```text
SharedKernel ← Domain ← Application ← Infrastructure ← API
```

Dependencies point **inwards only**. Concretely:

* `Domain` references only `SharedKernel`. It must never reference EF Core,
  ASP.NET, `HttpClient`, or any Application/Infrastructure type.
* `Application` declares interfaces (`IAIService`, `IVectorStore`,
  `ICacheService`, `IDataProvider`); `Infrastructure` implements them. When you
  need a new capability from infrastructure, **declare the interface in
  Application first**.
* `API` is the composition root. It is the only project allowed to know about
  every other one.

Verify after adding a project reference:

```bash
dotnet list src/AgentSystem.Domain/AgentSystem.Domain.csproj reference
```

## Non-negotiable rules

1. **Business rules live on aggregates, not in agents.** If a model could talk
   the system into an invalid state, the rule is in the wrong place. Agents call
   aggregate methods; aggregates enforce invariants and throw `DomainException`.

2. **Never cache a capability with side effects.** `Cacheable = true` is only for
   deterministic, read-only capabilities. A cached hit silently skips the work.

3. **Every capability declares `RequiredPermissions` and an `InputSchema`.** A
   capability with neither is a security and validation hole.

4. **Never block on async.** No `.Result`, no `.Wait()`. Library code uses
   `.ConfigureAwait(false)`; API controllers do not need it.

5. **Never commit a secret.** Signing keys, encryption keys and API keys go in
   user secrets or a secret store, never in `appsettings.json`.

6. **Never bypass a global query filter with a manual `Where`.** Use
   `IgnoreQueryFilters()` or a specification's `IncludeDeleted()`, so the intent
   is explicit and the other filter is not silently left applied.

7. **Do not add high-cardinality metric tags.** Agent *name*, not agent *id*.
   Capability name, not arguments.

## Known traps in this codebase

These have already caused real bugs. Do not reintroduce them.

| Trap | Why it breaks | Do instead |
| --- | --- | --- |
| `HasColumnType("nvarchar(max)")` in an EF configuration | SQL Server-specific; SQLite (the dev profile) fails at `EnsureCreated` | omit the column type; EF picks per provider |
| `u.Email.Value == x` in a LINQ query | `Email` is a value-converted value object; navigating into it is untranslatable | compare the whole value object: `u.Email == target` |
| `OrderBy(x => x.SomeDateTimeOffset)` on SQLite | SQLite cannot sort `DateTimeOffset` | already handled by `SqliteConventions`; if you add a new `DbContext`, call `SqliteConventions.StoreDateTimeOffsetsAsTicks` |
| `yield return` inside a `catch` | not legal C# | capture the failure into a local, yield after the `try/catch` |
| `$"""...{{ }}..."""` with literal JSON braces | single `$` treats `{{` as an escape | use `$$"""` and `{{placeholder}}` for interpolation |
| Using the EF **in-memory provider** for persistence tests | does not enforce unique indexes or apply converters faithfully | use real SQLite in memory (`DataSource=:memory:`) |
| `AddInMemoryCollection` in `WebApplicationFactory` | loses to `appsettings.Development.json` | use `UseEnvironment("Testing")` + `builder.UseSetting(...)` |

## Style

* File-scoped namespaces, 4-space indent, `_camelCase` private fields.
* Primary constructors are fine for small services; explicit constructors for
  anything with more than about four dependencies.
* Comments explain **why**, never what. If a line needs a comment to say what it
  does, rename something instead.
* In namespaces under `Application/UseCases/Permissions` and
  `Application/UseCases/System`, the folder name shadows `Permissions` and
  `System`. Those files use `using Perm = AgentSystem.SharedKernel.Constants.Permissions;`
  — follow that convention rather than fully qualifying.
* Prefer `Result`/`Result<T>` for expected outcomes; reserve exceptions for
  genuinely exceptional conditions.

## Definition of done

Before reporting a change complete:

- [ ] `dotnet build AgentSystem.sln` — zero errors, zero warnings
- [ ] `dotnet test` — all tests pass
- [ ] new behaviour has a test at the right layer (see
      `05-conventions-and-pitfalls.md` for which layer)
- [ ] no secret, connection string or key added to a tracked file
- [ ] if a public contract changed, `docs/source/*.md` updated and
      `dotnet run --project tools/AgentSystem.DocGen` re-run
