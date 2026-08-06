using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.Domain.Exceptions;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Support;

/// <summary>
/// Aggregate root for a customer support case. The customer-service agent
/// creates and updates these; a human takes over once the ticket is escalated.
/// </summary>
public sealed class SupportTicket : AggregateRoot, ITenantScoped, ISoftDeletable
{
    private readonly List<TicketNote> _notes = [];
    private readonly List<string> _tags = [];

    private SupportTicket()
    {
    }

    public Guid TenantId { get; set; }

    public string Reference { get; private set; } = null!;

    public Guid? CustomerId { get; private set; }

    public string CustomerName { get; private set; } = null!;

    public string? CustomerEmail { get; private set; }

    public string Subject { get; private set; } = null!;

    public string Description { get; private set; } = null!;

    public TicketStatus Status { get; private set; }

    public TicketPriority Priority { get; private set; }

    public Sentiment? Sentiment { get; private set; }

    public Guid? AssignedTo { get; private set; }

    public Guid? ConversationId { get; private set; }

    public DateTimeOffset? FirstResponseAt { get; private set; }

    public DateTimeOffset? ResolvedAt { get; private set; }

    /// <summary>Deadline the SLA policy attaches to this priority.</summary>
    public DateTimeOffset? SlaDueAt { get; private set; }

    public string? Resolution { get; private set; }

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public IReadOnlyList<TicketNote> Notes => _notes.AsReadOnly();

    public IReadOnlyCollection<string> Tags => _tags.AsReadOnly();

    public bool IsBreachingSla => SlaDueAt is not null && ResolvedAt is null && SlaDueAt < DateTimeOffset.UtcNow;

    /// <summary>Default resolution targets per priority. Override per tenant if required.</summary>
    public static TimeSpan SlaFor(TicketPriority priority) => priority switch
    {
        TicketPriority.Urgent => TimeSpan.FromHours(4),
        TicketPriority.High => TimeSpan.FromHours(12),
        TicketPriority.Normal => TimeSpan.FromDays(2),
        _ => TimeSpan.FromDays(5)
    };

    public static SupportTicket Create(
        Guid tenantId,
        string reference,
        string customerName,
        string subject,
        string description,
        TicketPriority priority = TicketPriority.Normal,
        Guid? customerId = null,
        string? customerEmail = null,
        Guid? conversationId = null)
    {
        var ticket = new SupportTicket
        {
            TenantId = Guard.AgainstEmpty(tenantId),
            Reference = Guard.AgainstNullOrWhiteSpace(reference).Trim().ToUpperInvariant(),
            CustomerId = customerId,
            CustomerName = Guard.AgainstNullOrWhiteSpace(customerName).Trim(),
            CustomerEmail = customerEmail,
            Subject = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(subject), 300).Trim(),
            Description = Guard.AgainstNullOrWhiteSpace(description),
            Status = TicketStatus.New,
            Priority = priority,
            ConversationId = conversationId,
            SlaDueAt = DateTimeOffset.UtcNow.Add(SlaFor(priority))
        };

        ticket.Raise(new SupportTicketCreatedEvent(ticket.Id, tenantId, priority, ticket.Subject));
        return ticket;
    }

    private static readonly Dictionary<TicketStatus, TicketStatus[]> AllowedTransitions = new()
    {
        [TicketStatus.New] = [TicketStatus.Open, TicketStatus.Escalated, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.Open] = [TicketStatus.Pending, TicketStatus.Escalated, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.Pending] = [TicketStatus.Open, TicketStatus.Escalated, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.Escalated] = [TicketStatus.Open, TicketStatus.Pending, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.Resolved] = [TicketStatus.Closed, TicketStatus.Open],
        [TicketStatus.Closed] = [TicketStatus.Open]
    };

    public void ChangeStatus(TicketStatus target)
    {
        if (Status == target)
        {
            return;
        }

        if (!AllowedTransitions.TryGetValue(Status, out var allowed) || !allowed.Contains(target))
        {
            throw new InvalidStateTransitionException(nameof(SupportTicket), Status.ToString(), target.ToString());
        }

        var previous = Status;
        Status = target;

        if (target is TicketStatus.Resolved)
        {
            ResolvedAt = DateTimeOffset.UtcNow;
        }
        else if (previous is TicketStatus.Resolved or TicketStatus.Closed && target is TicketStatus.Open)
        {
            ResolvedAt = null;
        }

        Raise(new SupportTicketStatusChangedEvent(Id, previous, target));
    }

    public void Reprioritise(TicketPriority priority)
    {
        if (Priority == priority)
        {
            return;
        }

        Priority = priority;
        if (ResolvedAt is null)
        {
            SlaDueAt = DateTimeOffset.UtcNow.Add(SlaFor(priority));
        }
    }

    public void Escalate(string reason, Guid? assignTo = null)
    {
        if (Status is TicketStatus.Closed)
        {
            throw new BusinessRuleViolationException("ticket.closed", "A closed ticket cannot be escalated.");
        }

        AssignedTo = assignTo;
        ChangeStatus(TicketStatus.Escalated);
        AddNote(reason, isInternal: true, authorId: assignTo);
        Raise(new SupportTicketEscalatedEvent(Id, reason, assignTo));
    }

    public void Assign(Guid userId)
    {
        AssignedTo = userId;
        if (Status is TicketStatus.New)
        {
            ChangeStatus(TicketStatus.Open);
        }
    }

    public void Resolve(string resolution)
    {
        Resolution = Guard.AgainstNullOrWhiteSpace(resolution);
        ChangeStatus(TicketStatus.Resolved);
    }

    public TicketNote AddNote(string body, bool isInternal, Guid? authorId, bool isAgentGenerated = false)
    {
        var note = TicketNote.Create(Id, body, isInternal, authorId, isAgentGenerated);
        _notes.Add(note);

        FirstResponseAt ??= isInternal ? null : note.CreatedAt;
        return note;
    }

    public void RecordSentiment(Sentiment sentiment)
    {
        Sentiment = sentiment;

        // A strongly negative signal raises urgency automatically so the SLA tightens.
        if (sentiment == Enums.Sentiment.VeryNegative && Priority < TicketPriority.High)
        {
            Reprioritise(TicketPriority.High);
        }
    }

    public void Tag(string tag)
    {
        tag = Guard.AgainstNullOrWhiteSpace(tag).Trim().ToLowerInvariant();
        if (!_tags.Contains(tag, StringComparer.Ordinal))
        {
            _tags.Add(tag);
        }
    }

    public void LinkConversation(Guid conversationId) => ConversationId = conversationId;
}

public sealed class TicketNote : Entity
{
    private TicketNote()
    {
    }

    public Guid TicketId { get; private set; }

    public string Body { get; private set; } = null!;

    /// <summary>Internal notes are never shown to the customer.</summary>
    public bool IsInternal { get; private set; }

    public Guid? AuthorId { get; private set; }

    public bool IsAgentGenerated { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static TicketNote Create(Guid ticketId, string body, bool isInternal, Guid? authorId, bool isAgentGenerated)
        => new()
        {
            TicketId = ticketId,
            Body = Guard.AgainstNullOrWhiteSpace(body),
            IsInternal = isInternal,
            AuthorId = authorId,
            IsAgentGenerated = isAgentGenerated,
            CreatedAt = DateTimeOffset.UtcNow
        };
}
