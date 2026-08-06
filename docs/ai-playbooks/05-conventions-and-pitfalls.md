# Playbook 05 — Conventions and pitfalls

Reference material for any change. Read the sections that apply.

## Where does my code go?

| I am writing… | Project | Folder |
| --- | --- | --- |
| A business rule or invariant | Domain | `Entities/<Area>/` |
| A value with no identity (money, e-mail) | Domain | `ValueObjects/` |
| Something that happened | Domain | `Events/DomainEvents.cs` |
| A reusable query | Domain | `Specifications/` |
| A contract for infrastructure | Application | `Common/Interfaces/` |
| Agent behaviour | Application | `Agents/Implementations/` |
| A command or query | Application | `UseCases/<Area>/` |
| Request-shape validation | Application | `Validators/Validators.cs` |
| An implementation of an Application interface | Infrastructure | matching folder |
| EF mapping | Infrastructure | `Persistence/Configurations/` |
| An HTTP endpoint | API | `Controllers/` |
| A cross-cutting HTTP concern | API | `Middleware/` |

If a class needs `DbContext`, `HttpClient` or `IConfiguration`, it belongs in
Infrastructure. If it needs `HttpContext`, it belongs in the API.

## Which layer do I test in?

| Behaviour | Project | Style |
| --- | --- | --- |
| Invariants, state machines, calculations | `Domain.Tests` | no mocks at all |
| Capability discovery, permissions, pipeline order, parsing | `Application.Tests` | NSubstitute for repositories |
| Crypto, policy evaluation, vector search, rate limiting, caching | `Infrastructure.Tests` | real implementations |
| EF mapping, filters, indexes, converters | `Infrastructure.Tests` | **real SQLite in memory** |
| Routing, auth, problem details, end to end | `API.Tests` | `WebApplicationFactory` |

A domain test that needs a mock is a signal that a dependency has leaked into the
domain. Fix the design, not the test.

### Persistence tests must use real SQLite

```csharp
_connection = new SqliteConnection("DataSource=:memory:");
await _connection.OpenAsync();

var options = new DbContextOptionsBuilder<ApplicationDbContext>()
    .UseSqlite(_connection)
    .Options;

_context = new ApplicationDbContext(options, new FixedTenantContext(TenantId));
await _context.Database.EnsureCreatedAsync();
```

The connection must stay open for the lifetime of the fixture — an in-memory
SQLite database is destroyed when its last connection closes.

The EF **in-memory provider** does not enforce unique indexes, does not apply
value converters faithfully, and does not translate queries. Two real defects in
this codebase were only caught because persistence tests use a real engine.

### API tests must use a dedicated environment

```csharp
builder.UseEnvironment("Testing");
builder.UseSetting("Infrastructure:DatabaseProvider", "InMemory");
```

`UseEnvironment("Development")` loads `appsettings.Development.json`, which
selects SQLite and will override you. `AddInMemoryCollection` inside
`ConfigureAppConfiguration` is applied too late for service registration to see
it — `UseSetting` is not.

Always surface the response body when an integration assertion fails:

```csharp
private static async Task ShouldHaveStatusAsync(HttpResponseMessage response, HttpStatusCode expected)
{
    if (response.StatusCode == expected) return;
    var body = await response.Content.ReadAsStringAsync();
    response.StatusCode.Should().Be(expected, "the server responded with: {0}", body);
}
```

A bare "expected 200 but got 500" tells you nothing.

## Entity Framework

### Never write a provider-specific column type

```csharp
builder.Property(x => x.Content).HasColumnType("nvarchar(max)");   // ✗ breaks SQLite
builder.Property(x => x.Content).IsRequired();                     // ✓ EF picks per provider
```

A `string` with no `HasMaxLength` maps to `nvarchar(max)` on SQL Server and
`TEXT` on SQLite automatically.

### Value objects need whole-object comparison

```csharp
.Where(u => u.Email.Value == normalised)      // ✗ untranslatable
.Where(u => EF.Property<string>(u, "Email") == normalised)   // ✗ cannot coerce the converted type

var target = Email.Create(normalised);
.Where(u => u.Email == target)                // ✓ EF applies the converter to both sides
```

### DateTimeOffset on SQLite

SQLite cannot sort or range-compare a `DateTimeOffset`. `SqliteConventions
.StoreDateTimeOffsetsAsTicks` handles this for both existing contexts. If you add
a new `DbContext` that may run on SQLite, call it from `OnModelCreating`.

### Backing fields for collections

Aggregates expose read-only collections over private lists. Map them explicitly:

```csharp
builder.HasMany(a => a.Capabilities).WithOne().HasForeignKey(c => c.AgentId);
builder.Navigation(a => a.Capabilities).UsePropertyAccessMode(PropertyAccessMode.Field);
```

For a `List<string>` stored as JSON, use the `Converters.JsonStringList` helper —
it supplies the `ValueComparer` that EF needs to detect changes.

### Migrations

```bash
./scripts/database/manage-migrations.ps1 -Action add -Name AddComplianceScreening
./scripts/database/manage-migrations.ps1 -Action script     # idempotent SQL
./scripts/database/manage-migrations.ps1 -Action bundle      # for production
```

Adding an enum member needs no migration — enums are stored as strings.

During a rolling deployment both versions run at once. Use expand/contract: add
nullable, backfill, then drop in a later release. Never rename in a single
deployment — it is a drop plus an add, and old pods will fail.

## C# gotchas that have bitten this codebase

### Raw string literals with JSON

```csharp
var prompt = $"""Respond with {{"ok": true}} and {text}""";     // ✗ CS9006
var prompt = $$"""Respond with {"ok": true} and {{text}}""";    // ✓
```

With `$$`, interpolation is `{{expr}}` and braces are literal.

### yield inside catch

```csharp
try { response = await Http.SendAsync(...); }
catch (Exception ex) { yield return Normalise(ex); yield break; }   // ✗ CS1631

// ✓ capture, then yield outside
HttpResponseMessage? response = null;
AIResponse? failure = null;
try { response = await Http.SendAsync(...); }
catch (Exception ex) { failure = Normalise(ex); }
if (failure is not null || response is null) { yield return failure ?? ...; yield break; }
```

### Namespace shadowing

Inside `Application.UseCases.Permissions`, the identifier `Permissions` resolves
to the namespace, not the constants class. Same for `System` in
`Application.UseCases.System`. Use the established aliases:

```csharp
using Perm = AgentSystem.SharedKernel.Constants.Permissions;
using CacheKeys = AgentSystem.SharedKernel.Constants.CacheKeys;
```

### Type-name collisions with libraries

`MarkdownParser.cs` in the DocGen tool prefixes its model types `Doc…`
(`DocHeading`, `DocParagraph`) because Markdig owns `HeadingBlock`,
`ParagraphBlock`, `ListBlock` and `QuoteBlock`. Prefix rather than fully
qualifying everywhere.

## Async

* `.ConfigureAwait(false)` in Domain, Application and Infrastructure. Controllers
  do not need it.
* Never `.Result` or `.Wait()`. One blocking call under load exhausts the thread
  pool.
* Pass the cancellation token through every layer.
* Bound parallelism explicitly:

```csharp
await Parallel.ForEachAsync(items,
    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
    async (item, token) => { /* ... */ });
```

## Result versus exception

| Situation | Use |
| --- | --- |
| Not found, conflict, permission denied, validation | `Result.Failure(Error.NotFound(...))` |
| Broken invariant inside an aggregate | `throw new DomainValidationException(code, message)` |
| Illegal state transition | `throw new InvalidStateTransitionException(...)` |
| Infrastructure fault | let it propagate; middleware turns it into a 500 |

`Error.Type` drives the HTTP status through `ApiControllerBase.FromResult`.
Error codes are `area.reason` in lower snake case and are part of the public
contract — clients switch on them, so do not rename one casually.

## Security

* Every controller action carries `[RequiresPermission(...)]` or an explicit
  `[AllowAnonymous]`. There is no unguarded default.
* Every capability declares `RequiredPermissions`.
* Anything secret is stored through `ISecretProtector`, never in clear.
* Anything logged that could contain a secret goes through `MaskSensitive()`.
* Never widen a global query filter to "fix" a query.
* New configuration that holds a credential goes in user secrets and the k8s
  Secret template, never in `appsettings.json`.

## Performance

* `AsNoTracking()` on read-only queries — specifications do this via
  `UseNoTracking()`.
* `AsSplitQuery()` when including more than one collection.
* Query the child table directly rather than loading an aggregate with a large
  history.
* Cache with `GetOrCreateAsync`, never a manual get-then-set — the stampede guard
  is in `GetOrCreateAsync`.
* Never cache anything with side effects.
* Metric tags stay low-cardinality: names, not identifiers.

## Documentation

Human docs are in `docs/source/*.md` and render to `docs/pdf/`. Update the
relevant part when you change a public contract, then:

```bash
dotnet run --project tools/AgentSystem.DocGen
```

Update these playbooks when you change an extension point — they are the
instructions the next agent will follow.

## Before you report done

```bash
dotnet build AgentSystem.sln     # zero errors, zero warnings
dotnet test                      # all green
```

- [ ] behaviour tested at the correct layer
- [ ] no secret in a tracked file
- [ ] no provider-specific SQL type in an EF configuration
- [ ] no blocking async call
- [ ] docs and playbooks updated if a contract or extension point changed
- [ ] state clearly what you changed, what you verified, and anything you left out
