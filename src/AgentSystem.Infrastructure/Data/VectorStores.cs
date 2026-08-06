using System.Collections.Concurrent;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AgentSystem.Infrastructure.Data;

public sealed class VectorStoreOptions
{
    public const string SectionName = "VectorStore";

    /// <summary><c>InMemory</c> or <c>PgVector</c>.</summary>
    public string Provider { get; set; } = "InMemory";

    public string ConnectionString { get; set; } = string.Empty;

    public string TableName { get; set; } = "document_vectors";

    /// <summary>Must match the embedding model's output size.</summary>
    public int Dimensions { get; set; } = 768;

    /// <summary><c>hnsw</c> (better recall/latency) or <c>ivfflat</c> (faster build).</summary>
    public string IndexType { get; set; } = "hnsw";

    /// <summary>IVFFlat list count. Rule of thumb: rows / 1000.</summary>
    public int IvfLists { get; set; } = 100;
}

/// <summary>
/// Process-local vector store. Adequate for development, tests and small
/// corpora; it does a full linear scan, so switch to pgvector once the corpus
/// outgrows memory.
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private readonly ConcurrentDictionary<Guid, VectorRecord> _records = new();
    private readonly ILogger<InMemoryVectorStore> _logger;

    public InMemoryVectorStore(ILogger<InMemoryVectorStore> logger) => _logger = logger;

    public Task UpsertAsync(IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
    {
        foreach (var record in records)
        {
            _records[record.Id] = record;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VectorMatch>> SearchAsync(float[] queryEmbedding, VectorSearchOptions options, CancellationToken cancellationToken = default)
    {
        var matches = _records.Values
            .Where(r => options.TenantId is null || r.TenantId == options.TenantId)
            .Where(r => MatchesMetadata(r, options.MetadataFilter))
            .Select(r => new VectorMatch(
                r.Id, r.Text, VectorMath.CosineSimilarity(queryEmbedding, r.Embedding), r.DocumentId, r.Metadata))
            .Where(m => m.Score >= options.MinScore)
            .OrderByDescending(m => m.Score)
            .Take(options.TopK)
            .ToArray();

        return Task.FromResult<IReadOnlyList<VectorMatch>>(matches);
    }

    /// <summary>
    /// Blends the cosine score with a simple lexical overlap score. The lexical
    /// half catches exact identifiers and rare terms that embeddings smooth over.
    /// </summary>
    public async Task<IReadOnlyList<VectorMatch>> HybridSearchAsync(
        float[] queryEmbedding,
        string keywordQuery,
        VectorSearchOptions options,
        CancellationToken cancellationToken = default)
    {
        // Over-fetch before re-ranking so a strong lexical match is not cut by the vector pass.
        var vectorCandidates = await SearchAsync(
            queryEmbedding,
            options with { TopK = options.TopK * 3, MinScore = 0d },
            cancellationToken).ConfigureAwait(false);

        var terms = Tokenise(keywordQuery);

        var reranked = vectorCandidates
            .Select(m => m with { Score = Blend(m.Score, LexicalScore(m.Text, terms), options.VectorWeight) })
            .Where(m => m.Score >= options.MinScore)
            .OrderByDescending(m => m.Score)
            .Take(options.TopK)
            .ToArray();

        return reranked;
    }

    public Task DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        foreach (var id in _records.Where(r => r.Value.DocumentId == documentId).Select(r => r.Key).ToArray())
        {
            _records.TryRemove(id, out _);
        }

        return Task.CompletedTask;
    }

    public Task<int> CountAsync(Guid? tenantId = null, CancellationToken cancellationToken = default)
        => Task.FromResult(_records.Values.Count(r => tenantId is null || r.TenantId == tenantId));

    public Task EnsureIndexAsync(CancellationToken cancellationToken = default)
    {
        // A linear scan needs no index; the method exists so callers stay uniform.
        _logger.LogDebug("In-memory vector store requires no index");
        return Task.CompletedTask;
    }

    internal static bool MatchesMetadata(VectorRecord record, IReadOnlyDictionary<string, string>? filter)
        => filter is null || filter.Count == 0 ||
           (record.Metadata is not null &&
            filter.All(f => record.Metadata.TryGetValue(f.Key, out var value) &&
                            string.Equals(value, f.Value, StringComparison.OrdinalIgnoreCase)));

    internal static IReadOnlyCollection<string> Tokenise(string text)
        => [.. text.ToLowerInvariant()
            .Split([' ', '\t', '\n', '\r', '.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '"', '\''],
                StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 2)
            .Distinct()];

    /// <summary>Fraction of query terms present in the passage, in [0, 1].</summary>
    internal static double LexicalScore(string text, IReadOnlyCollection<string> terms)
    {
        if (terms.Count == 0)
        {
            return 0d;
        }

        var lower = text.ToLowerInvariant();
        var hits = terms.Count(term => lower.Contains(term, StringComparison.Ordinal));

        return hits / (double)terms.Count;
    }

    internal static double Blend(double vectorScore, double lexicalScore, double vectorWeight)
        => (vectorScore * vectorWeight) + (lexicalScore * (1d - vectorWeight));
}

/// <summary>
/// PostgreSQL + pgvector store.
///
/// Similarity is computed in the database with the <c>&lt;=&gt;</c> cosine
/// distance operator, so only the top-k rows cross the wire. Raw Npgsql is used
/// rather than an EF provider to keep the vector column type out of the main
/// model.
/// </summary>
public sealed class PgVectorStore : IVectorStore
{
    private readonly VectorStoreOptions _options;
    private readonly ILogger<PgVectorStore> _logger;

    public PgVectorStore(VectorStoreOptions options, ILogger<PgVectorStore> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task UpsertAsync(IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
    {
        var batch = records.ToArray();

        if (batch.Length == 0)
        {
            return;
        }

        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var record in batch)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                INSERT INTO {_options.TableName} (id, tenant_id, document_id, content, embedding, metadata)
                VALUES (@id, @tenant_id, @document_id, @content, @embedding::vector, @metadata::jsonb)
                ON CONFLICT (id) DO UPDATE
                SET content = EXCLUDED.content,
                    embedding = EXCLUDED.embedding,
                    metadata = EXCLUDED.metadata
                """;

            command.Parameters.AddWithValue("id", record.Id);
            command.Parameters.AddWithValue("tenant_id", (object?)record.TenantId ?? DBNull.Value);
            command.Parameters.AddWithValue("document_id", (object?)record.DocumentId ?? DBNull.Value);
            command.Parameters.AddWithValue("content", record.Text);
            command.Parameters.AddWithValue("embedding", ToVectorLiteral(record.Embedding));
            command.Parameters.AddWithValue("metadata", JsonSerializer.Serialize(record.Metadata ?? new Dictionary<string, string>(), JsonDefaults.Options));

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Upserted {Count} vector(s) into {Table}", batch.Length, _options.TableName);
    }

    public async Task<IReadOnlyList<VectorMatch>> SearchAsync(
        float[] queryEmbedding,
        VectorSearchOptions options,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // 1 - cosine distance yields cosine similarity, matching the in-memory store's scale.
        command.CommandText = $"""
            SELECT id, document_id, content, metadata, 1 - (embedding <=> @query::vector) AS score
            FROM {_options.TableName}
            WHERE (@tenant_id::uuid IS NULL OR tenant_id = @tenant_id::uuid)
            ORDER BY embedding <=> @query::vector
            LIMIT @limit
            """;

        command.Parameters.AddWithValue("query", ToVectorLiteral(queryEmbedding));
        command.Parameters.AddWithValue("tenant_id", (object?)options.TenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", options.TopK);

        return await ReadMatchesAsync(command, options.MinScore, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs cosine similarity and PostgreSQL full-text ranking in one statement
    /// and blends them, so the database does the heavy lifting.
    /// </summary>
    public async Task<IReadOnlyList<VectorMatch>> HybridSearchAsync(
        float[] queryEmbedding,
        string keywordQuery,
        VectorSearchOptions options,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, document_id, content, metadata,
                   (@vector_weight * (1 - (embedding <=> @query::vector)))
                 + ((1 - @vector_weight) * COALESCE(ts_rank(to_tsvector('simple', content), plainto_tsquery('simple', @keywords)), 0)) AS score
            FROM {_options.TableName}
            WHERE (@tenant_id::uuid IS NULL OR tenant_id = @tenant_id::uuid)
            ORDER BY score DESC
            LIMIT @limit
            """;

        command.Parameters.AddWithValue("query", ToVectorLiteral(queryEmbedding));
        command.Parameters.AddWithValue("keywords", keywordQuery);
        command.Parameters.AddWithValue("vector_weight", options.VectorWeight);
        command.Parameters.AddWithValue("tenant_id", (object?)options.TenantId ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", options.TopK);

        return await ReadMatchesAsync(command, options.MinScore, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<VectorMatch>> ReadMatchesAsync(
        NpgsqlCommand command,
        double minScore,
        CancellationToken cancellationToken)
    {
        var matches = new List<VectorMatch>();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var score = reader.GetDouble(4);

            if (score < minScore)
            {
                continue;
            }

            var metadataJson = reader.IsDBNull(3) ? null : reader.GetString(3);

            matches.Add(new VectorMatch(
                reader.GetGuid(0),
                reader.GetString(2),
                score,
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                metadataJson?.FromJson<Dictionary<string, string>>()));
        }

        return matches;
    }

    public async Task DeleteByDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {_options.TableName} WHERE document_id = @document_id";
        command.Parameters.AddWithValue("document_id", documentId);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountAsync(Guid? tenantId = null, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {_options.TableName} WHERE (@tenant_id::uuid IS NULL OR tenant_id = @tenant_id::uuid)";
        command.Parameters.AddWithValue("tenant_id", (object?)tenantId ?? DBNull.Value);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    /// <summary>
    /// Creates the extension, table and ANN index if absent. Safe to call on
    /// every start; each statement is idempotent.
    /// </summary>
    public async Task EnsureIndexAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var statements = new[]
        {
            "CREATE EXTENSION IF NOT EXISTS vector",
            $"""
             CREATE TABLE IF NOT EXISTS {_options.TableName} (
                 id UUID PRIMARY KEY,
                 tenant_id UUID NULL,
                 document_id UUID NULL,
                 content TEXT NOT NULL,
                 embedding vector({_options.Dimensions}) NOT NULL,
                 metadata JSONB NULL,
                 created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
             )
             """,
            $"CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_tenant ON {_options.TableName} (tenant_id)",
            $"CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_document ON {_options.TableName} (document_id)",
            $"CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_content_fts ON {_options.TableName} USING GIN (to_tsvector('simple', content))",
            _options.IndexType.Equals("ivfflat", StringComparison.OrdinalIgnoreCase)
                ? $"CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_embedding ON {_options.TableName} USING ivfflat (embedding vector_cosine_ops) WITH (lists = {_options.IvfLists})"
                : $"CREATE INDEX IF NOT EXISTS ix_{_options.TableName}_embedding ON {_options.TableName} USING hnsw (embedding vector_cosine_ops)"
        };

        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;

            try
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PostgresException ex)
            {
                // A missing pgvector extension is a deployment problem, not a
                // reason to abort startup - log it and continue.
                _logger.LogError(ex, "pgvector setup statement failed: {Sql}", sql);
            }
        }

        _logger.LogInformation("pgvector table {Table} and {IndexType} index are ready", _options.TableName, _options.IndexType);
    }

    /// <summary>pgvector accepts the literal form <c>[1,2,3]</c>.</summary>
    internal static string ToVectorLiteral(float[] embedding)
        => "[" + string.Join(',', embedding.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture))) + "]";
}
