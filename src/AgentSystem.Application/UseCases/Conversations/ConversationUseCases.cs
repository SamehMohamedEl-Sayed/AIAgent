using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Domain.Specifications;
using AgentSystem.SharedKernel.Abstractions;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;
using CacheKeys = AgentSystem.SharedKernel.Constants.CacheKeys;
using AgentSystem.SharedKernel.Results;
using AutoMapper;
using MediatR;

namespace AgentSystem.Application.UseCases.Conversations;

public sealed record StartConversationCommand : IRequest<Result<ConversationDto>>, ITransactionalCommand, IAuthorizedRequest
{
    public required Guid AgentId { get; init; }
    public string? Title { get; init; }
    public string? ExternalReference { get; init; }

    /// <summary>Optional opening instruction stored as the conversation's system message.</summary>
    public string? SystemPrompt { get; init; }

    public string RequiredPermission => Perm.CreateConversation;
}

public sealed class StartConversationHandler(
    IConversationRepository conversations,
    IAgentRepository agents,
    IUnitOfWork unitOfWork,
    ICurrentUser currentUser,
    IMapper mapper)
    : IRequestHandler<StartConversationCommand, Result<ConversationDto>>
{
    public async Task<Result<ConversationDto>> Handle(StartConversationCommand request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<ConversationDto>(Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var agent = await agents.GetByIdAsync(request.AgentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return Result.Failure<ConversationDto>(Error.NotFound("agent.not_found", $"Agent '{request.AgentId}' was not found."));
        }

        var conversation = Conversation.Start(tenantId, agent.Id, currentUser.UserId, request.Title, request.ExternalReference);

        var systemPrompt = request.SystemPrompt ?? agent.Configuration.SystemPrompt;
        if (!string.IsNullOrWhiteSpace(systemPrompt))
        {
            conversation.Append(Domain.Enums.MessageRole.System, systemPrompt, systemPrompt.Length / 4);
        }

        await conversations.AddAsync(conversation, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success(mapper.Map<ConversationDto>(conversation));
    }
}

public sealed record PostMessageCommand : IRequest<Result<ExecutionResultDto>>, IAuthorizedRequest
{
    public required Guid ConversationId { get; init; }
    public required string Message { get; init; }

    /// <summary>Defaults to <c>ChatContinuation</c>, the conversational capability.</summary>
    public string Capability { get; init; } = "ChatContinuation";

    public string RequiredPermission => Perm.ExecuteAgent;
}

public sealed class PostMessageHandler(
    IConversationRepository conversations,
    Application.Agents.IAgentRuntime runtime,
    IMapper mapper)
    : IRequestHandler<PostMessageCommand, Result<ExecutionResultDto>>
{
    public async Task<Result<ExecutionResultDto>> Handle(PostMessageCommand request, CancellationToken cancellationToken)
    {
        var conversation = await conversations.GetByIdAsync(request.ConversationId, cancellationToken).ConfigureAwait(false);
        if (conversation is null)
        {
            return Result.Failure<ExecutionResultDto>(
                Error.NotFound("conversation.not_found", $"Conversation '{request.ConversationId}' was not found."));
        }

        if (conversation.Status is Domain.Enums.ConversationStatus.Closed or Domain.Enums.ConversationStatus.Archived)
        {
            return Result.Failure<ExecutionResultDto>(
                Error.Conflict("conversation.closed", "The conversation is closed and cannot accept new messages."));
        }

        var outcome = await runtime.ExecuteAsync(new Application.Agents.AgentExecutionRequest
        {
            AgentId = conversation.AgentId,
            Capability = request.Capability,
            ConversationId = conversation.Id,
            Prompt = request.Message,
            ArgumentsJson = new { message = request.Message }.ToJsonString()
        }, cancellationToken).ConfigureAwait(false);

        return outcome.IsSuccess
            ? Result.Success(mapper.Map<ExecutionResultDto>(outcome.Value))
            : Result.Failure<ExecutionResultDto>(outcome.Error);
    }
}

public sealed record GetConversationQuery(Guid ConversationId, int MaxMessages = 100)
    : IRequest<Result<ConversationDto>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ViewConversation;
}

public sealed class GetConversationHandler(IConversationRepository conversations, IMapper mapper)
    : IRequestHandler<GetConversationQuery, Result<ConversationDto>>
{
    public async Task<Result<ConversationDto>> Handle(GetConversationQuery request, CancellationToken cancellationToken)
    {
        var conversation = await conversations
            .GetWithMessagesAsync(request.ConversationId, Math.Clamp(request.MaxMessages, 1, 1000), cancellationToken)
            .ConfigureAwait(false);

        return conversation is null
            ? Result.Failure<ConversationDto>(Error.NotFound("conversation.not_found", $"Conversation '{request.ConversationId}' was not found."))
            : Result.Success(mapper.Map<ConversationDto>(conversation));
    }
}

public sealed record ListConversationsQuery(Guid? AgentId = null, int Take = 50)
    : IRequest<Result<IReadOnlyList<ConversationDto>>>, IAuthorizedRequest
{
    public string RequiredPermission => Perm.ViewConversation;
}

public sealed class ListConversationsHandler(IConversationRepository conversations, ICurrentUser currentUser, IMapper mapper)
    : IRequestHandler<ListConversationsQuery, Result<IReadOnlyList<ConversationDto>>>
{
    public async Task<Result<IReadOnlyList<ConversationDto>>> Handle(ListConversationsQuery request, CancellationToken cancellationToken)
    {
        if (currentUser.TenantId is not { } tenantId)
        {
            return Result.Failure<IReadOnlyList<ConversationDto>>(
                Error.Unauthorized("auth.no_tenant", "The request does not carry a tenant context."));
        }

        var specification = new ActiveConversationsSpec(tenantId, request.AgentId, currentUser.UserId);
        var items = await conversations.ListAsync(specification, cancellationToken).ConfigureAwait(false);

        return Result.Success<IReadOnlyList<ConversationDto>>(
            [.. items.Take(Math.Clamp(request.Take, 1, 200)).Select(mapper.Map<ConversationDto>)]);
    }
}

public sealed record CloseConversationCommand(Guid ConversationId, bool Archive = false)
    : IRequest<Result>, ITransactionalCommand, IAuthorizedRequest
{
    public string RequiredPermission => Perm.CreateConversation;
}

public sealed class CloseConversationHandler(IConversationRepository conversations, IUnitOfWork unitOfWork)
    : IRequestHandler<CloseConversationCommand, Result>
{
    public async Task<Result> Handle(CloseConversationCommand request, CancellationToken cancellationToken)
    {
        var conversation = await conversations.GetByIdAsync(request.ConversationId, cancellationToken).ConfigureAwait(false);
        if (conversation is null)
        {
            return Result.Failure(Error.NotFound("conversation.not_found", $"Conversation '{request.ConversationId}' was not found."));
        }

        if (request.Archive)
        {
            conversation.Archive();
        }
        else
        {
            conversation.Close();
        }

        conversations.Update(conversation);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }
}

internal static class AnonymousJsonExtensions
{
    /// <summary>Small helper so handlers can build argument payloads inline.</summary>
    public static string ToJsonString<T>(this T value) => JsonSerializer.Serialize(value, SharedKernel.Extensions.JsonDefaults.Options);
}


