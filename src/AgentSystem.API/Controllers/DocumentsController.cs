using AgentSystem.API.Authentication;
using AgentSystem.Application.DTOs;
using AgentSystem.Application.UseCases.Documents;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Knowledge-base ingestion and retrieval. Uploaded documents are chunked,
/// embedded and indexed so agents can ground their answers in them.
/// </summary>
[ApiVersion("1.0")]
public sealed class DocumentsController : ApiControllerBase
{
    /// <summary>Upload ceiling, matched to the validator and the server body limit.</summary>
    public const int MaxUploadBytes = 50 * 1024 * 1024;

    /// <summary>
    /// Uploads and indexes a document. Supply <c>extractedText</c> when the file
    /// is a binary format the server cannot parse (PDF, DOCX) - the extraction
    /// step belongs to the caller or a pre-processing pipeline.
    /// </summary>
    [HttpPost]
    [RequiresPermission(Perm.IngestDocument)]
    [RequestSizeLimit(MaxUploadBytes)]
    [ProducesResponseType(typeof(DocumentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Ingest(
        IFormFile file,
        [FromForm] string? tags,
        [FromForm] string? language,
        [FromForm] string? extractedText,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new ProblemDetails { Title = "A non-empty file is required.", Status = StatusCodes.Status400BadRequest });
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

        var command = new IngestDocumentCommand
        {
            FileName = file.FileName,
            ContentType = file.ContentType,
            Content = buffer.ToArray(),
            ExtractedText = extractedText,
            Language = language,
            Tags = tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        };

        return FromResult(await Mediator.Send(command, cancellationToken));
    }

    /// <summary>
    /// Hybrid vector + keyword search. <c>vectorWeight</c> of 1.0 is pure
    /// semantic search, 0.0 pure keyword search.
    /// </summary>
    [HttpGet("search")]
    [RequiresPermission(Perm.SearchDocument)]
    [ProducesResponseType(typeof(IReadOnlyList<SearchResultDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Search(
        [FromQuery] string query,
        [FromQuery] int topK = 8,
        [FromQuery] double minScore = 0.3d,
        [FromQuery] double vectorWeight = 0.7d,
        CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new SearchDocumentsQuery
        {
            Query = query,
            TopK = topK,
            MinScore = minScore,
            VectorWeight = vectorWeight
        }, cancellationToken));

    /// <summary>Removes a document, its chunks and its vectors.</summary>
    [HttpDelete("{documentId:guid}")]
    [RequiresPermission(Perm.DeleteData)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid documentId, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new DeleteDocumentCommand(documentId), cancellationToken));
}
