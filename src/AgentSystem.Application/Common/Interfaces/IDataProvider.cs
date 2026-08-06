using AgentSystem.Domain.Specifications;

namespace AgentSystem.Application.Common.Interfaces;

/// <summary>
/// Uniform read/write surface over heterogeneous back-ends. The same agent code
/// can address a SQL table, a spreadsheet, a CSV file or a REST resource by
/// swapping the provider behind this interface.
/// </summary>
public interface IDataProvider
{
    /// <summary>Discriminator used to select this provider: <c>sql</c>, <c>vector</c>, <c>excel</c>, <c>csv</c>, <c>rest</c>.</summary>
    string Kind { get; }

    bool IsReadOnly { get; }

    Task<T?> GetByIdAsync<T>(object id, CancellationToken cancellationToken = default) where T : class;

    Task<IEnumerable<T>> GetAllAsync<T>(CancellationToken cancellationToken = default) where T : class;

    Task<IEnumerable<T>> FindAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default) where T : class;

    Task<T> AddAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class;

    Task<T> UpdateAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class;

    Task DeleteAsync<T>(object id, CancellationToken cancellationToken = default) where T : class;

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Escape hatch for provider-native queries. <paramref name="parameters"/> is
    /// bound rather than interpolated - never concatenate user input into
    /// <paramref name="query"/>.
    /// </summary>
    Task<IEnumerable<T>> QueryAsync<T>(string query, object? parameters = null, CancellationToken cancellationToken = default);
}

/// <summary>Resolves a data provider by the key an agent declared in its data sources.</summary>
public interface IDataProviderFactory
{
    IDataProvider Get(string kind);

    bool IsRegistered(string kind);

    IReadOnlyCollection<string> RegisteredKinds { get; }
}

/// <summary>Bulk-oriented operations that would be inefficient one row at a time.</summary>
public interface IBulkDataProvider
{
    /// <summary>Inserts in partitions so a large payload does not blow the transaction log.</summary>
    Task<int> BulkInsertAsync<T>(IEnumerable<T> entities, int batchSize = 1000, CancellationToken cancellationToken = default) where T : class;

    Task<int> BulkUpdateAsync<T>(IEnumerable<T> entities, int batchSize = 1000, CancellationToken cancellationToken = default) where T : class;

    Task<int> BulkDeleteAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default) where T : class;
}

// ---------------------------------------------------------------------------
// Vector search
// ---------------------------------------------------------------------------

public sealed record VectorRecord(
    Guid Id,
    float[] Embedding,
    string Text,
    Guid? TenantId = null,
    Guid? DocumentId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record VectorMatch(
    Guid Id,
    string Text,
    double Score,
    Guid? DocumentId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record VectorSearchOptions
{
    public int TopK { get; init; } = 8;

    /// <summary>Matches below this cosine score are discarded.</summary>
    public double MinScore { get; init; } = 0.0d;

    public Guid? TenantId { get; init; }

    public IReadOnlyDictionary<string, string>? MetadataFilter { get; init; }

    /// <summary>
    /// Weight of the vector score in hybrid search; the lexical score takes the
    /// remainder. 1.0 is pure vector search, 0.0 pure keyword search.
    /// </summary>
    public double VectorWeight { get; init; } = 0.7d;
}

/// <summary>
/// Nearest-neighbour store. The pgvector implementation pushes the search into
/// the database; the in-memory one is for development and tests.
/// </summary>
public interface IVectorStore
{
    Task UpsertAsync(IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<VectorMatch>> SearchAsync(float[] queryEmbedding, VectorSearchOptions options, CancellationToken cancellationToken = default);

    /// <summary>Combines vector similarity with a keyword score using reciprocal-rank style weighting.</summary>
    Task<IReadOnlyList<VectorMatch>> HybridSearchAsync(float[] queryEmbedding, string keywordQuery, VectorSearchOptions options, CancellationToken cancellationToken = default);

    Task DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    Task<int> CountAsync(Guid? tenantId = null, CancellationToken cancellationToken = default);

    /// <summary>Creates or rebuilds the ANN index (IVFFlat/HNSW where supported).</summary>
    Task EnsureIndexAsync(CancellationToken cancellationToken = default);
}

// ---------------------------------------------------------------------------
// File processing
// ---------------------------------------------------------------------------

public sealed record SheetReadOptions
{
    public string? SheetName { get; init; }
    public int HeaderRow { get; init; } = 1;
    public int? MaxRows { get; init; }
}

public sealed record TabularData(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows)
{
    public int RowCount => Rows.Count;

    public static TabularData Empty => new([], []);
}

public interface IExcelService
{
    Task<TabularData> ReadAsync(Stream stream, SheetReadOptions? options = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<T>> ReadAsync<T>(Stream stream, SheetReadOptions? options = null, CancellationToken cancellationToken = default) where T : class, new();

    Task<byte[]> WriteAsync<T>(IEnumerable<T> rows, string sheetName = "Data", CancellationToken cancellationToken = default);

    Task<byte[]> WriteAsync(TabularData data, string sheetName = "Data", CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces an empty workbook whose header row matches <typeparamref name="T"/>,
    /// for users to fill in and upload back.
    /// </summary>
    Task<byte[]> CreateTemplateAsync<T>(string sheetName = "Template", CancellationToken cancellationToken = default);
}

public sealed record CsvOptions
{
    public string Delimiter { get; init; } = ",";
    public bool HasHeader { get; init; } = true;
    public string Encoding { get; init; } = "utf-8";
}

public interface ICsvService
{
    Task<TabularData> ReadAsync(Stream stream, CsvOptions? options = null, CancellationToken cancellationToken = default);

    IAsyncEnumerable<T> StreamAsync<T>(Stream stream, CsvOptions? options = null, CancellationToken cancellationToken = default) where T : class;

    Task<byte[]> WriteAsync<T>(IEnumerable<T> rows, CsvOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>Blob storage for uploaded documents and generated reports.</summary>
public interface IFileStorage
{
    Task<string> SaveAsync(Stream content, string fileName, string contentType, Guid? tenantId = null, CancellationToken cancellationToken = default);

    Task<Stream?> OpenAsync(string storageKey, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string storageKey, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default);
}
