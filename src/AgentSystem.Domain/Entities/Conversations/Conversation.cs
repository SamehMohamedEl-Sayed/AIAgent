using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.Domain.Exceptions;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Conversations;

/// <summary>
/// Aggregate root for a threaded exchange between a principal and an agent.
/// Messages are append-only; the aggregate enforces the ordering and the
/// running token total used for context-window trimming.
/// </summary>
public sealed class Conversation : AggregateRoot, ITenantScoped, ISoftDeletable
{
    private readonly List<Message> _messages = [];

    private Conversation()
    {
    }

    public Guid TenantId { get; set; }

    public Guid AgentId { get; private set; }

    public Guid? UserId { get; private set; }

    public string Title { get; private set; } = null!;

    public ConversationStatus Status { get; private set; }

    public Sentiment? LastSentiment { get; private set; }

    /// <summary>External correlation - e.g. a support ticket or CRM case reference.</summary>
    public string? ExternalReference { get; private set; }

    public int TotalTokens { get; private set; }

    public DateTimeOffset? LastMessageAt { get; private set; }

    public string? EscalationReason { get; private set; }

    public Guid? AssignedTo { get; private set; }

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public IReadOnlyList<Message> Messages => _messages.AsReadOnly();

    public static Conversation Start(Guid tenantId, Guid agentId, Guid? userId, string? title = null, string? externalReference = null)
    {
        Guard.AgainstEmpty(tenantId);
        Guard.AgainstEmpty(agentId);

        var conversation = new Conversation
        {
            TenantId = tenantId,
            AgentId = agentId,
            UserId = userId,
            Title = string.IsNullOrWhiteSpace(title) ? "New conversation" : title.Trim(),
            Status = ConversationStatus.Active,
            ExternalReference = externalReference
        };

        conversation.Raise(new ConversationStartedEvent(conversation.Id, agentId, userId));
        return conversation;
    }

    public Message Append(MessageRole role, string content, int tokenCount = 0, string? toolName = null, string? metadata = null)
    {
        if (Status is ConversationStatus.Closed or ConversationStatus.Archived)
        {
            throw new BusinessRuleViolationException("conversation.closed", "Cannot append to a closed conversation.");
        }

        var message = Message.Create(Id, _messages.Count, role, content, tokenCount, toolName, metadata);
        _messages.Add(message);
        TotalTokens += tokenCount;
        LastMessageAt = message.CreatedAt;

        if (Status is ConversationStatus.Idle)
        {
            Status = ConversationStatus.Active;
        }

        Raise(new MessageAppendedEvent(Id, message.Id, role, tokenCount));
        return message;
    }

    /// <summary>
    /// The trailing window replayed into the next prompt. The system message, if
    /// present, is always retained so the agent never loses its instructions.
    /// </summary>
    public IReadOnlyList<Message> GetContextWindow(int maxMessages)
    {
        if (maxMessages <= 0 || _messages.Count == 0)
        {
            return [];
        }

        if (_messages.Count <= maxMessages)
        {
            return _messages.AsReadOnly();
        }

        var window = new List<Message>(maxMessages);
        var system = _messages.FirstOrDefault(m => m.Role == MessageRole.System);
        if (system is not null)
        {
            window.Add(system);
        }

        window.AddRange(_messages
            .Where(m => m.Role != MessageRole.System)
            .TakeLast(maxMessages - window.Count));

        return window;
    }

    public void RecordSentiment(Sentiment sentiment) => LastSentiment = sentiment;

    public void Rename(string title) => Title = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(title), 300).Trim();

    public void Escalate(string reason, Guid? assignTo = null)
    {
        if (Status is ConversationStatus.Closed or ConversationStatus.Archived)
        {
            throw new BusinessRuleViolationException("conversation.closed", "A closed conversation cannot be escalated.");
        }

        Status = ConversationStatus.Escalated;
        EscalationReason = Guard.AgainstNullOrWhiteSpace(reason);
        AssignedTo = assignTo;
        Raise(new ConversationEscalatedEvent(Id, reason, assignTo));
    }

    public void GoIdle()
    {
        if (Status is ConversationStatus.Active)
        {
            Status = ConversationStatus.Idle;
        }
    }

    public void Close()
    {
        if (Status is ConversationStatus.Closed or ConversationStatus.Archived)
        {
            return;
        }

        Status = ConversationStatus.Closed;
        Raise(new ConversationClosedEvent(Id, Status));
    }

    public void Archive()
    {
        Status = ConversationStatus.Archived;
        Raise(new ConversationClosedEvent(Id, Status));
    }
}

public sealed class Message : Entity
{
    private Message()
    {
    }

    public Guid ConversationId { get; private set; }

    /// <summary>Zero-based position, guaranteeing a stable replay order.</summary>
    public int Sequence { get; private set; }

    public MessageRole Role { get; private set; }

    public string Content { get; private set; } = null!;

    public int TokenCount { get; private set; }

    /// <summary>Set when <see cref="Role"/> is <see cref="MessageRole.Tool"/>.</summary>
    public string? ToolName { get; private set; }

    /// <summary>Free-form JSON: citations, tool arguments, provider trace ids.</summary>
    public string? Metadata { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static Message Create(Guid conversationId, int sequence, MessageRole role, string content, int tokenCount, string? toolName, string? metadata)
    {
        if (role == MessageRole.Tool && string.IsNullOrWhiteSpace(toolName))
        {
            throw new DomainValidationException("message.tool_name_required", "A tool message must name the tool that produced it.");
        }

        return new Message
        {
            ConversationId = conversationId,
            Sequence = sequence,
            Role = role,
            Content = content ?? string.Empty,
            TokenCount = Guard.AgainstNegative(tokenCount),
            ToolName = toolName,
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }
}
