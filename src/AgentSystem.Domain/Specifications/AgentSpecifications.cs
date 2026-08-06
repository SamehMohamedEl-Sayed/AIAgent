using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.Domain.Enums;

namespace AgentSystem.Domain.Specifications;

/// <summary>
/// Ready-made queries. Composing these keeps filtering rules in one place
/// instead of scattered across handlers; add new ones alongside rather than
/// hand-rolling LINQ in the Application layer.
/// </summary>
public sealed class AgentsByTenantSpec : Specification<Agent>
{
    public AgentsByTenantSpec(Guid tenantId, AgentType? type = null, bool onlyEnabled = false, string? nameContains = null)
    {
        Where(a => a.TenantId == tenantId);

        if (type is not null)
        {
            Where(a => a.Type == type.Value);
        }

        if (onlyEnabled)
        {
            Where(a => a.IsEnabled);
        }

        if (!string.IsNullOrWhiteSpace(nameContains))
        {
            var term = nameContains.Trim();
            Where(a => a.Name.Contains(term));
        }

        ApplyOrderBy(a => a.Name);
        UseNoTracking();
    }
}

public sealed class AgentWithCapabilitiesSpec : Specification<Agent>
{
    public AgentWithCapabilitiesSpec(Guid agentId)
    {
        Where(a => a.Id == agentId);
        AddInclude(a => a.Capabilities);
        AddInclude(a => a.DataSources);
        UseSplitQuery();
    }
}

public sealed class AgentsNeedingAttentionSpec : Specification<Agent>
{
    /// <summary>Enabled agents whose success rate has fallen below the threshold.</summary>
    public AgentsNeedingAttentionSpec(Guid tenantId, double maxSuccessRate = 0.9d, long minExecutions = 10)
    {
        Where(a => a.TenantId == tenantId
                   && a.IsEnabled
                   && a.TotalExecutions >= minExecutions
                   && (a.TotalExecutions - a.FailedExecutions) < a.TotalExecutions * maxSuccessRate);

        ApplyOrderByDescending(a => a.FailedExecutions);
        UseNoTracking();
    }
}

public sealed class ActiveConversationsSpec : Specification<Conversation>
{
    public ActiveConversationsSpec(Guid tenantId, Guid? agentId = null, Guid? userId = null)
    {
        Where(c => c.TenantId == tenantId &&
                   (c.Status == ConversationStatus.Active || c.Status == ConversationStatus.Idle));

        if (agentId is not null)
        {
            Where(c => c.AgentId == agentId.Value);
        }

        if (userId is not null)
        {
            Where(c => c.UserId == userId.Value);
        }

        ApplyOrderByDescending(c => c.LastMessageAt!);
        UseNoTracking();
    }
}

public sealed class EscalatedConversationsSpec : Specification<Conversation>
{
    public EscalatedConversationsSpec(Guid tenantId)
    {
        Where(c => c.TenantId == tenantId && c.Status == ConversationStatus.Escalated);
        ApplyOrderBy(c => c.CreatedAt);
        UseNoTracking();
    }
}

public sealed class OpenTicketsSpec : Specification<SupportTicket>
{
    public OpenTicketsSpec(Guid tenantId, TicketPriority? minPriority = null, Guid? assignedTo = null)
    {
        Where(t => t.TenantId == tenantId &&
                   t.Status != TicketStatus.Closed &&
                   t.Status != TicketStatus.Resolved);

        if (minPriority is not null)
        {
            Where(t => t.Priority >= minPriority.Value);
        }

        if (assignedTo is not null)
        {
            Where(t => t.AssignedTo == assignedTo.Value);
        }

        ApplyOrderByDescending(t => t.Priority);
        UseNoTracking();
    }
}

public sealed class ContractsByStatusSpec : Specification<WakalaContract>
{
    public ContractsByStatusSpec(Guid tenantId, WakalaContractStatus? status = null, DateOnly? maturingBefore = null)
    {
        Where(c => c.TenantId == tenantId);

        if (status is not null)
        {
            Where(c => c.Status == status.Value);
        }

        if (maturingBefore is not null)
        {
            Where(c => c.MaturityDate <= maturingBefore.Value);
        }

        ApplyOrderBy(c => c.MaturityDate);
        UseNoTracking();
    }
}

public sealed class ContractWithLedgerSpec : Specification<WakalaContract>
{
    public ContractWithLedgerSpec(Guid contractId)
    {
        Where(c => c.Id == contractId);
        AddInclude(c => c.Terms);
        AddInclude(c => c.Transactions);
        UseSplitQuery();
    }
}
