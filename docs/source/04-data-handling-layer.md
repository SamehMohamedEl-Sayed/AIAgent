# Data Handling Layer

*Repositories, specifications, the uniform data-provider abstraction, vector
search, and file processing.*

## Two ways to reach data

The system exposes data through two deliberately different abstractions.

| | `IRepository<T>` | `IDataProvider` |
| --- | --- | --- |
| Scope | one aggregate root, one database | any back-end: SQL, vector, Excel, CSV, REST |
| Typed | strongly, per aggregate | loosely, per call |
| Used by | use-case handlers | agents addressing their declared data sources |
| Transactional | yes, via `IUnitOfWork` | only the SQL provider |

Use the repository for domain work. Use the data provider when an agent needs to
read from whatever source an administrator attached to it.

## Repositories and the unit of work

`Repository<T>` deliberately never calls `SaveChanges`. Committing is the unit of
work's job, so several repository calls share one transaction.

`UnitOfWork` owns the transaction and, after a successful save, dispatches the
domain events collected from tracked aggregates. Failures in an in-process
handler are logged rather than rethrown: the transaction has already committed,
and the outbox row remains for the durable relay to retry.

Nested `BeginTransactionAsync` calls join the outer transaction instead of
opening a new one, and the in-memory provider gets a no-op scope so the same code
path works in tests.

## The specification pattern

A specification describes a query without knowing how it will be executed:

```csharp
public sealed class AgentsByTenantSpec : Specification<Agent>
{
    public AgentsByTenantSpec(Guid tenantId, AgentType? type = null,
                             bool onlyEnabled = false, string? nameContains = null)
    {
        Where(a => a.TenantId == tenantId);

        if (type is not null)       Where(a => a.Type == type.Value);
        if (onlyEnabled)            Where(a => a.IsEnabled);
        if (nameContains is not null) Where(a => a.Name.Contains(nameContains));

        ApplyOrderBy(a => a.Name);
        UseNoTracking();
    }
}
```

`Where` composes with `AndAlso`, which rebinds parameters so several predicates
merge into one expression tree. `SpecificationEvaluator` translates the whole
thing into an EF query.

Useful switches:

| Method | Effect |
| --- | --- |
| `UseNoTracking()` | read-only projection, no change tracking |
| `UseSplitQuery()` | separate SQL per collection include, avoiding cartesian explosion |
| `IncludeDeleted()` | bypasses the soft-delete filter |
| `ApplyPaging(skip, take)` | in-query paging |

`IsSatisfiedBy` evaluates the same specification in memory, which is handy for
unit tests and for filtering cached collections.

## Global query filters

`ApplicationDbContext` builds two filters per entity type at model creation:

* **Soft delete** — `!e.IsDeleted` for anything implementing `ISoftDeletable`.
* **Tenancy** — `e.TenantId == CurrentTenantId || CurrentTenantId == null` for
  anything implementing `ITenantScoped`.

The null tolerance lets background jobs and the seeder read without an ambient
tenant. Bypass a filter explicitly with `IgnoreQueryFilters()` or
`IncludeDeleted()` — never by writing a manual `Where`, which would leave the
other filter applied inconsistently.

## Soft delete and audit

Deleting a soft-deletable entity is rewritten by `AuditInterceptor` into a flag
update: the row survives for audit, and the global filter hides it. Every insert,
update and delete also writes an `AuditEntry` capturing who, what, when and
where, with these properties redacted:

```text
PasswordHash   KeyHash   SecretCipher   MfaSecret   Embedding   RowVersion
```

A "modified" entry whose values did not actually change is discarded rather than
recorded as noise.

## Data providers

### SqlDataProvider

EF Core-backed, supports specifications and raw parameterised SQL. Parameters are
bound by the provider, never interpolated. It also implements `IBulkDataProvider`,
which inserts in partitions and clears the change tracker between batches so
memory stays flat across a long import.

### VectorDataProvider

Two implementations behind `IVectorStore`:

* **`InMemoryVectorStore`** — linear scan, for development, tests and small
  corpora.
* **`PgVectorStore`** — PostgreSQL with pgvector. Similarity is computed in the
  database with the `<=>` cosine-distance operator, so only the top-k rows cross
  the wire.

`EnsureIndexAsync` is idempotent and creates the extension, table, tenant and
document indexes, a GIN full-text index, and either an HNSW or IVFFlat ANN index.

#### Hybrid search

Pure vector search misses exact identifiers and rare terms; pure keyword search
misses paraphrase. `HybridSearchAsync` blends both:

```text
score = vectorWeight × cosineSimilarity + (1 − vectorWeight) × lexicalScore
```

`vectorWeight` of 1.0 is pure semantic search, 0.0 pure keyword search; the
default is 0.7. On pgvector both halves are computed in one statement using
`ts_rank`. The in-memory store over-fetches three times `TopK` before re-ranking,
so a strong lexical match is not cut by the vector pass.

### ExcelDataProvider and CsvDataProvider

Read-only providers that address a stored file by storage key:

```csharp
var rows = await provider.QueryAsync<ContractRow>(
    "tenant-id/2026/02/abc123.xlsx",
    new { sheet = "Contracts", headerRow = 1, maxRows = 5000 });
```

Write operations throw `NotSupportedException` rather than silently doing
nothing — generate a workbook with `IExcelService.WriteAsync` and store it instead.

> ClosedXML (MIT) is used rather than EPPlus, whose 5.x line requires a
> commercial licence. The read, write and template surface is equivalent.

### RestApiDataProvider

Presents a remote REST resource through the same interface. It handles OAuth2
client-credentials acquisition with refresh a minute before expiry, response
caching, and automatic pagination that stops on a short page. `ExtractCollection`
tolerates a bare array or the common envelope shapes (`data`, `items`, `results`,
`value`, `records`).

`FindAsync` fetches then filters locally, because a remote API cannot evaluate an
arbitrary expression tree. For large collections prefer `QueryAsync` with a
server-side query string.

## Document ingestion

`IngestDocumentCommand` performs the full pipeline:

1. Hash the bytes (SHA-256). An identical re-upload is a no-op rather than a
   duplicate index.
2. Store the blob and register or version the `Document` aggregate.
3. Split the text into 1,000-character chunks with 150 characters of overlap.
   Splitting prefers paragraph then sentence boundaries, falling back to a hard
   cut so one enormous paragraph still gets chunked. The overlap keeps a sentence
   that straddles a boundary retrievable from either side.
4. Embed every chunk in one provider call.
5. Upsert into the vector store and mark the document indexed.

Binary formats (PDF, DOCX) should be pre-extracted by the caller and passed as
`extractedText`; text extraction is not part of this system.

## Customising the data layer

### Adding a repository method

Add it to the aggregate's interface in `Domain/Interfaces/Repositories.cs` and
implement it in `Infrastructure/Persistence/Repositories/`. Prefer a
specification when the query is expressible as one — it stays testable in memory.

### Registering a new data provider kind

```csharp
public sealed class MongoDataProvider : IDataProvider
{
    public string Kind => "mongo";
    public bool IsReadOnly => false;
    // ...
}

services.AddScoped<IDataProvider, MongoDataProvider>();
```

`DataProviderFactory` keys on `Kind`, so agents can immediately declare a data
source of kind `mongo`. Add the kind to the validator's allow-list in
`Validators.cs` if you want `CreateAgentCommand` to accept it.

### Switching to pgvector

```json
"VectorStore": {
  "Provider": "PgVector",
  "ConnectionString": "Host=postgres;Database=agentsystem;Username=postgres;Password=...",
  "TableName": "document_vectors",
  "Dimensions": 1536,
  "IndexType": "hnsw"
}
```

`Dimensions` **must** match the embedding model's output size — 768 for
`nomic-embed-text`, 1536 for `text-embedding-3-small`. A mismatch is rejected by
pgvector at insert time. Changing the embedding model requires re-indexing every
document.

Choose `hnsw` for better recall and query latency, `ivfflat` for faster index
builds on very large corpora; for IVFFlat set `IvfLists` to roughly rows ÷ 1000.

### Tuning chunking

`ChunkSize` and `ChunkOverlap` are constants on `IngestDocumentHandler`. Larger
chunks give the model more context per passage but blunt retrieval precision;
smaller chunks sharpen retrieval but fragment reasoning. Changing them requires
re-ingesting existing documents.

### Changing the database provider

```json
"Infrastructure": { "DatabaseProvider": "SqlServer" }   // or Sqlite, InMemory
```

SQLite is supported for development. Note that SQLite cannot sort or
range-compare a `DateTimeOffset` column, so `SqliteConventions` stores those as
UTC ticks; this is applied automatically and is invisible to application code.
Decimal comparison on SQLite is also lossy, so use SQL Server or PostgreSQL for
any environment where monetary queries matter.
