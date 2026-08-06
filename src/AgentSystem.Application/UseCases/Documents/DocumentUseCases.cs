using System.Security.Cryptography;
using System.Text;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;
using CacheKeys = AgentSystem.SharedKernel.Constants.CacheKeys;
using AgentSystem.SharedKernel.Extensions;
using AgentSystem.SharedKernel.Results;
using AutoMapper;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.UseCases.Documents;

/// <summary>
/// Ingests a document: stores the bytes, splits the text into overlapping
/// chunks, embeds each chunk and writes them to the vector store.
/// </summary>
public sealed record IngestDocumentCommand : IRequest<Result<DocumentDto>>, ITransactionalCommand, IAuthorizedRequest
{
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required byte[] Content { get; init; }

    /// <summary>Plain text extracted from the file. When null the raw bytes are decoded as UTF-8.</summary>
    public string? ExtractedText { get; init; }

    public IReadOnlyList<string>? Tags { get; init; }
    public string? Language { get; init; }

    public string RequiredPermission => Perm.IngestDocument;
}

public sealed class IngestDocumentHandler(
    IDocumentRepository documents,
    IUnitOfWork unitOfWork,
    IFileStorage storage,
    IVectorStore vectors,
    IAIProviderFactory providers,
    ICurrentUser currentUser,
    IMapper mapper,
    ILogger<IngestDocumentHandler> logger)
    : IRequestHandler<IngestDocumentCommand, Result<DocumentDto>>
{
    /// <summary>Characters per chunk. Roughly 250 tokens at four characters each.</summary>
    public const int ChunkSize = 1000;

    /// <summary>Overlap keeps a sentence that straddles a boundary retrievable from either side.</summary>
    public const int ChunkOverlap = 150;

    public async Task<Result<DocumentDto>> Handle(IngestDocumentCommand request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<DocumentDto>(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        if (request.Content.Length == 0)
        {
            return Result.Failure<DocumentDto>(Error.Validation("document.empty", "The uploaded document is empty."));
        }

        var hash = Convert.ToHexString(SHA256.HashData(request.Content)).ToLowerInvariant();

        // Re-uploading identical bytes is a no-op rather than a duplicate index.
        var existing = await documents.GetByContentHashAsync(tenantId, hash, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Status == Domain.Enums.DocumentStatus.Indexed)
        {
            logger.LogInformation("Document {FileName} already indexed under hash {Hash}", request.FileName, hash[..12]);
            return Result.Success(mapper.Map<DocumentDto>(existing));
        }

        using var stream = new MemoryStream(request.Content);
        var storageKey = await storage
            .SaveAsync(stream, request.FileName, request.ContentType, tenantId, cancellationToken)
            .ConfigureAwait(false);

        var document = existing ?? Document.Register(
            tenantId, request.FileName, request.ContentType, storageKey,
            request.Content.Length, hash, request.Tags, request.Language);

        if (existing is not null)
        {
            document.StartNewVersion(storageKey, hash, request.Content.Length);
        }

        document.BeginProcessing();

        var text = request.ExtractedText ?? Encoding.UTF8.GetString(request.Content);
        var chunks = SplitIntoChunks(text, ChunkSize, ChunkOverlap);

        if (chunks.Count == 0)
        {
            document.MarkFailed("No extractable text was found in the document.");
            await PersistAsync(document, existing is null, cancellationToken).ConfigureAwait(false);
            return Result.Failure<DocumentDto>(Error.Validation("document.no_text", "No extractable text was found."));
        }

        var provider = providers.Get();
        var embedding = await provider
            .CreateEmbeddingAsync(new EmbeddingRequest { Inputs = chunks, TenantId = tenantId }, cancellationToken)
            .ConfigureAwait(false);

        if (!embedding.IsSuccess || embedding.Embeddings.Count != chunks.Count)
        {
            document.MarkFailed(embedding.ErrorMessage ?? "Embedding failed.");
            await PersistAsync(document, existing is null, cancellationToken).ConfigureAwait(false);
            return Result.Failure<DocumentDto>(Error.Unavailable("document.embedding_failed", embedding.ErrorMessage ?? "Embedding failed."));
        }

        var records = new List<VectorRecord>(chunks.Count);

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = document.AddChunk(i, chunks[i], embedding.Embeddings[i]);
            records.Add(new VectorRecord(
                chunk.Id,
                embedding.Embeddings[i],
                chunks[i],
                tenantId,
                document.Id,
                new Dictionary<string, string> { ["fileName"] = document.FileName, ["ordinal"] = i.ToString() }));
        }

        await vectors.UpsertAsync(records, cancellationToken).ConfigureAwait(false);
        document.MarkIndexed();

        await PersistAsync(document, existing is null, cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Indexed {FileName} into {ChunkCount} chunks for tenant {TenantId}",
            document.FileName, records.Count, tenantId);

        return Result.Success(mapper.Map<DocumentDto>(document));
    }

    private async Task PersistAsync(Document document, bool isNew, CancellationToken cancellationToken)
    {
        if (isNew)
        {
            await documents.AddAsync(document, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            documents.Update(document);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Splits on paragraph boundaries where possible, falling back to a hard cut
    /// so a single enormous paragraph still gets chunked.
    /// </summary>
    internal static IReadOnlyList<string> SplitIntoChunks(string text, int chunkSize, int overlap)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        text = text.Trim();

        if (text.Length <= chunkSize)
        {
            return [text];
        }

        var chunks = new List<string>();
        var position = 0;

        while (position < text.Length)
        {
            var length = Math.Min(chunkSize, text.Length - position);
            var slice = text.Substring(position, length);

            // Prefer to end on a paragraph or sentence boundary.
            if (position + length < text.Length)
            {
                var boundary = slice.LastIndexOf("\n\n", StringComparison.Ordinal);
                if (boundary < chunkSize / 2)
                {
                    boundary = slice.LastIndexOf(". ", StringComparison.Ordinal);
                }

                if (boundary > chunkSize / 2)
                {
                    slice = slice[..(boundary + 1)];
                    length = boundary + 1;
                }
            }

            var trimmed = slice.Trim();
            if (trimmed.Length > 0)
            {
                chunks.Add(trimmed);
            }

            var advance = Math.Max(1, length - overlap);
            position += advance;
        }

        return chunks;
    }
}

public sealed record SearchDocumentsQuery : IRequest<Result<IReadOnlyList<SearchResultDto>>>, IAuthorizedRequest
{
    public required string Query { get; init; }
    public int TopK { get; init; } = 8;
    public double MinScore { get; init; } = 0.3d;

    /// <summary>1.0 is pure vector search, 0.0 pure keyword search.</summary>
    public double VectorWeight { get; init; } = 0.7d;

    public string RequiredPermission => Perm.SearchDocument;
}

public sealed class SearchDocumentsHandler(
    IVectorStore vectors,
    IAIProviderFactory providers,
    ICurrentUser currentUser)
    : IRequestHandler<SearchDocumentsQuery, Result<IReadOnlyList<SearchResultDto>>>
{
    public async Task<Result<IReadOnlyList<SearchResultDto>>> Handle(SearchDocumentsQuery request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return Result.Failure<IReadOnlyList<SearchResultDto>>(Error.Validation("search.query_required", "A query is required."));
        }

        var embedding = await providers.Get()
            .CreateEmbeddingAsync(new EmbeddingRequest { Inputs = [request.Query], TenantId = currentUser.TenantId }, cancellationToken)
            .ConfigureAwait(false);

        if (!embedding.IsSuccess || embedding.Embeddings.Count == 0)
        {
            return Result.Failure<IReadOnlyList<SearchResultDto>>(
                Error.Unavailable("search.embedding_failed", embedding.ErrorMessage ?? "The query could not be embedded."));
        }

        var matches = await vectors.HybridSearchAsync(
            embedding.Embeddings[0],
            request.Query,
            new VectorSearchOptions
            {
                TopK = Math.Clamp(request.TopK, 1, 50),
                MinScore = request.MinScore,
                TenantId = currentUser.TenantId,
                VectorWeight = Math.Clamp(request.VectorWeight, 0d, 1d)
            },
            cancellationToken).ConfigureAwait(false);

        return Result.Success<IReadOnlyList<SearchResultDto>>(
        [
            .. matches.Select(m => new SearchResultDto(
                m.Id,
                m.DocumentId,
                m.Text.Truncate(500),
                m.Score,
                m.Metadata?.GetValueOrDefault("section")))
        ]);
    }
}

public sealed record DeleteDocumentCommand(Guid DocumentId) : IRequest<Result>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => Perm.DeleteData;
}

public sealed class DeleteDocumentHandler(
    IDocumentRepository documents,
    IUnitOfWork unitOfWork,
    IVectorStore vectors,
    IFileStorage storage,
    ICurrentUser currentUser)
    : IRequestHandler<DeleteDocumentCommand, Result>
{
    public async Task<Result> Handle(DeleteDocumentCommand request, CancellationToken cancellationToken)
    {
        var document = await documents.GetByIdAsync(request.DocumentId, cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            return Result.Failure(Error.NotFound("document.not_found", $"Document '{request.DocumentId}' was not found."));
        }

        await vectors.DeleteByDocumentAsync(document.Id, cancellationToken).ConfigureAwait(false);
        await storage.DeleteAsync(document.StorageKey, cancellationToken).ConfigureAwait(false);

        document.IsDeleted = true;
        document.DeletedAt = DateTimeOffset.UtcNow;
        document.DeletedBy = currentUser.UserId;

        documents.Update(document);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }
}


