using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Documents;

/// <summary>
/// Aggregate root for a knowledge-base document. The binary lives in blob
/// storage; this aggregate owns the metadata and the chunk/embedding index
/// that vector search runs against.
/// </summary>
public sealed class Document : AggregateRoot, ITenantScoped, ISoftDeletable
{
    private readonly List<DocumentChunk> _chunks = [];
    private readonly List<string> _tags = [];

    private Document()
    {
    }

    public Guid TenantId { get; set; }

    public string FileName { get; private set; } = null!;

    public string ContentType { get; private set; } = null!;

    /// <summary>Key in the configured blob store; not a filesystem path.</summary>
    public string StorageKey { get; private set; } = null!;

    public long SizeInBytes { get; private set; }

    /// <summary>SHA-256 of the source bytes - used to skip re-ingesting duplicates.</summary>
    public string ContentHash { get; private set; } = null!;

    public DocumentStatus Status { get; private set; }

    public string? FailureReason { get; private set; }

    /// <summary>Incremented whenever the same logical document is re-ingested.</summary>
    public int Version { get; private set; }

    public string? Language { get; private set; }

    public IReadOnlyCollection<string> Tags => _tags.AsReadOnly();

    public IReadOnlyList<DocumentChunk> Chunks => _chunks.AsReadOnly();

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public static Document Register(
        Guid tenantId,
        string fileName,
        string contentType,
        string storageKey,
        long sizeInBytes,
        string contentHash,
        IEnumerable<string>? tags = null,
        string? language = null)
    {
        var document = new Document
        {
            TenantId = Guard.AgainstEmpty(tenantId),
            FileName = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(fileName), 400),
            ContentType = Guard.AgainstNullOrWhiteSpace(contentType),
            StorageKey = Guard.AgainstNullOrWhiteSpace(storageKey),
            SizeInBytes = sizeInBytes,
            ContentHash = Guard.AgainstNullOrWhiteSpace(contentHash),
            Status = DocumentStatus.Pending,
            Version = 1,
            Language = language
        };

        if (tags is not null)
        {
            document._tags.AddRange(tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim().ToLowerInvariant()).Distinct());
        }

        return document;
    }

    public void BeginProcessing()
    {
        Status = DocumentStatus.Processing;
        FailureReason = null;
    }

    public DocumentChunk AddChunk(int ordinal, string text, float[] embedding, string? section = null)
    {
        var chunk = DocumentChunk.Create(Id, ordinal, text, embedding, section);
        _chunks.Add(chunk);
        return chunk;
    }

    public void MarkIndexed()
    {
        Status = DocumentStatus.Indexed;
        FailureReason = null;
        Raise(new DocumentIngestedEvent(Id, TenantId, FileName, _chunks.Count));
    }

    public void MarkFailed(string reason)
    {
        Status = DocumentStatus.Failed;
        FailureReason = reason;
        Raise(new DocumentIndexingFailedEvent(Id, reason));
    }

    /// <summary>Discards the previous chunk set and bumps the version for re-indexing.</summary>
    public void StartNewVersion(string storageKey, string contentHash, long sizeInBytes)
    {
        StorageKey = Guard.AgainstNullOrWhiteSpace(storageKey);
        ContentHash = Guard.AgainstNullOrWhiteSpace(contentHash);
        SizeInBytes = sizeInBytes;
        Version++;
        _chunks.Clear();
        Status = DocumentStatus.Pending;
    }

    public void Tag(string tag)
    {
        tag = Guard.AgainstNullOrWhiteSpace(tag).Trim().ToLowerInvariant();
        if (!_tags.Contains(tag, StringComparer.Ordinal))
        {
            _tags.Add(tag);
        }
    }
}

public sealed class DocumentChunk : Entity
{
    private DocumentChunk()
    {
    }

    public Guid DocumentId { get; private set; }

    public int Ordinal { get; private set; }

    public string Text { get; private set; } = null!;

    /// <summary>
    /// Dense representation of <see cref="Text"/>. Stored as a JSON array on
    /// relational back-ends and as a native <c>vector</c> column on pgvector.
    /// </summary>
    public float[] Embedding { get; private set; } = [];

    public int EmbeddingDimensions => Embedding.Length;

    /// <summary>Heading or page the chunk came from, used for citations.</summary>
    public string? Section { get; private set; }

    public int TokenCount { get; private set; }

    internal static DocumentChunk Create(Guid documentId, int ordinal, string text, float[] embedding, string? section)
        => new()
        {
            DocumentId = documentId,
            Ordinal = Guard.AgainstNegative(ordinal),
            Text = Guard.AgainstNullOrWhiteSpace(text),
            Embedding = embedding ?? [],
            Section = section,
            // Rough heuristic - four characters per token. Replace with a real
            // tokenizer via ITokenCounter if exact accounting matters.
            TokenCount = Math.Max(1, text.Length / 4)
        };
}
