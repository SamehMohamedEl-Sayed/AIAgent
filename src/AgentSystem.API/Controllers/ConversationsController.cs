using AgentSystem.API.Authentication;
using AgentSystem.Application.DTOs;
using AgentSystem.Application.UseCases.Conversations;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Threaded conversations with an agent. A conversation supplies the memory
/// window an agent replays into each prompt, so multi-turn exchanges stay
/// coherent without the client resending history.
/// </summary>
[ApiVersion("1.0")]
public sealed class ConversationsController : ApiControllerBase
{
    /// <summary>Lists the caller's active conversations.</summary>
    [HttpGet]
    [RequiresPermission(Perm.ViewConversation)]
    [ProducesResponseType(typeof(IReadOnlyList<ConversationDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] Guid? agentId, [FromQuery] int take = 50, CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new ListConversationsQuery(agentId, take), cancellationToken));

    /// <summary>Returns a conversation with its trailing messages.</summary>
    [HttpGet("{conversationId:guid}")]
    [RequiresPermission(Perm.ViewConversation)]
    [ProducesResponseType(typeof(ConversationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid conversationId, [FromQuery] int maxMessages = 100, CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new GetConversationQuery(conversationId, maxMessages), cancellationToken));

    /// <summary>Starts a conversation against an agent.</summary>
    [HttpPost]
    [RequiresPermission(Perm.CreateConversation)]
    [ProducesResponseType(typeof(ConversationDto), StatusCodes.Status201Created)]
    public async Task<IActionResult> Start([FromBody] StartConversationCommand command, CancellationToken cancellationToken)
        => CreatedFromResult(
            await Mediator.Send(command, cancellationToken),
            nameof(Get),
            dto => new { conversationId = dto.Id, version = "1.0" });

    /// <summary>Posts a message and returns the agent's reply.</summary>
    [HttpPost("{conversationId:guid}/messages")]
    [RequiresPermission(Perm.ExecuteAgent)]
    [ProducesResponseType(typeof(ExecutionResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PostMessage(Guid conversationId, [FromBody] PostMessageRequest request, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new PostMessageCommand
        {
            ConversationId = conversationId,
            Message = request.Message,
            Capability = request.Capability ?? "ChatContinuation"
        }, cancellationToken));

    /// <summary>Closes a conversation, optionally archiving it.</summary>
    [HttpPost("{conversationId:guid}/close")]
    [RequiresPermission(Perm.CreateConversation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Close(Guid conversationId, [FromQuery] bool archive = false, CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new CloseConversationCommand(conversationId, archive), cancellationToken));
}

public sealed record PostMessageRequest
{
    public required string Message { get; init; }

    /// <summary>Defaults to <c>ChatContinuation</c>.</summary>
    public string? Capability { get; init; }
}
