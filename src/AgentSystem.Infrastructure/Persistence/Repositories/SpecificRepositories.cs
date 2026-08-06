using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Tenancy;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace AgentSystem.Infrastructure.Persistence.Repositories;

public sealed class AgentRepository(ApplicationDbContext context) : Repository<Agent>(context), IAgentRepository
{
    public async Task<Agent?> GetWithCapabilitiesAsync(Guid id, CancellationToken cancellationToken = default)
        => await Set
            .Include(a => a.Capabilities)
            .Include(a => a.DataSources)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            .ConfigureAwait(false);

    public async Task<Agent?> GetByNameAsync(Guid tenantId, string name, CancellationToken cancellationToken = default)
        => await Set
            .FirstOrDefaultAsync(a => a.TenantId == tenantId && a.Name == name, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Agent>> GetEnabledAsync(Guid tenantId, CancellationToken cancellationToken = default)
        => await Set
            .AsNoTracking()
            .Where(a => a.TenantId == tenantId && a.IsEnabled)
            .OrderBy(a => a.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Queries the execution table directly rather than loading the whole agent
    /// with its history - an agent may have millions of executions.
    /// </summary>
    public async Task<IReadOnlyList<AgentExecution>> GetRecentExecutionsAsync(Guid agentId, int take, CancellationToken cancellationToken = default)
        => await Context.AgentExecutions
            .AsNoTracking()
            .Where(e => e.AgentId == agentId)
            .OrderByDescending(e => e.StartedAt)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

public sealed class ConversationRepository(ApplicationDbContext context) : Repository<Conversation>(context), IConversationRepository
{
    /// <summary>
    /// Loads only the trailing <paramref name="maxMessages"/> messages, then
    /// restores chronological order, so a long conversation stays cheap to open.
    /// </summary>
    public async Task<Conversation?> GetWithMessagesAsync(Guid id, int maxMessages, CancellationToken cancellationToken = default)
    {
        var conversation = await Set.FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (conversation is null)
        {
            return null;
        }

        await Context.Entry(conversation)
            .Collection(c => c.Messages)
            .Query()
            .OrderByDescending(m => m.Sequence)
            .Take(maxMessages)
            .LoadAsync(cancellationToken)
            .ConfigureAwait(false);

        return conversation;
    }

    public async Task<IReadOnlyList<Conversation>> GetForUserAsync(Guid userId, int take, CancellationToken cancellationToken = default)
        => await Set
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

public sealed class DocumentRepository(ApplicationDbContext context) : Repository<Document>(context), IDocumentRepository
{
    public async Task<Document?> GetByContentHashAsync(Guid tenantId, string contentHash, CancellationToken cancellationToken = default)
        => await Set
            .FirstOrDefaultAsync(d => d.TenantId == tenantId && d.ContentHash == contentHash, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Lexical fallback used by hybrid search. Uses a LIKE scan, which is
    /// adequate for moderate corpora; switch to a full-text index (SQL Server
    /// CONTAINS / PostgreSQL tsvector) for large ones.
    /// </summary>
    public async Task<IReadOnlyList<DocumentChunk>> SearchTextAsync(Guid tenantId, string query, int take, CancellationToken cancellationToken = default)
    {
        var pattern = $"%{query.Trim()}%";

        return await Context.DocumentChunks
            .AsNoTracking()
            .Where(c => Context.Documents.Any(d => d.Id == c.DocumentId && d.TenantId == tenantId))
            .Where(c => EF.Functions.Like(c.Text, pattern))
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}

public sealed class UserRepository(ApplicationDbContext context) : Repository<User>(context), IUserRepository
{
    public async Task<User?> GetByEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        var normalised = email.Trim().ToLowerInvariant();

        // Email is persisted through a value converter, so the whole value
        // object is compared: EF applies the converter to both sides. Reaching
        // into u.Email.Value instead would not translate.
        var target = Email.Create(normalised);

        // Sign-in happens before a tenant is known, so the tenant filter is bypassed.
        return await Set
            .IgnoreQueryFilters()
            .Include(u => u.Roles)
            .Where(u => !u.IsDeleted)
            .FirstOrDefaultAsync(u => u.Email == target, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<User?> GetWithRolesAsync(Guid id, CancellationToken cancellationToken = default)
        => await Set
            .Include(u => u.Roles)
            .FirstOrDefaultAsync(u => u.Id == id, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Role>> GetRolesForUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => await (from userRole in Context.UserRoles
                  join role in Context.Roles on userRole.RoleId equals role.Id
                  where userRole.UserId == userId
                  select role)
            .AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

public sealed class RoleRepository(ApplicationDbContext context) : Repository<Role>(context), IRoleRepository
{
    public async Task<Role?> GetByNameAsync(Guid tenantId, string name, CancellationToken cancellationToken = default)
        => await Set
            .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.Name == name, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Role>> GetAllForTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
        => await Set
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId)
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

public sealed class ApiKeyRepository(ApplicationDbContext context) : Repository<ApiKey>(context), IApiKeyRepository
{
    /// <summary>
    /// The prefix is the non-secret lookup handle; the caller then verifies the
    /// full key against <c>KeyHash</c>. Filters are ignored because the tenant
    /// is not yet known at authentication time.
    /// </summary>
    public async Task<ApiKey?> FindByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => await Set
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(k => k.KeyPrefix == prefix, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<ApiKey>> GetExpiringAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
        => await Set
            .AsNoTracking()
            .Where(k => !k.IsRevoked && k.ExpiresAt != null && k.ExpiresAt <= before)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}

public sealed class TenantRepository(ApplicationDbContext context) : Repository<Tenant>(context), ITenantRepository
{
    public async Task<Tenant?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalised = slug.Trim().ToLowerInvariant();

        return await Set
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Slug == normalised, cancellationToken)
            .ConfigureAwait(false);
    }
}

public sealed class WakalaContractRepository(ApplicationDbContext context) : Repository<WakalaContract>(context), IWakalaContractRepository
{
    public async Task<WakalaContract?> GetByReferenceAsync(Guid tenantId, string reference, CancellationToken cancellationToken = default)
        => await Set
            .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Reference == reference.ToUpperInvariant(), cancellationToken)
            .ConfigureAwait(false);

    public async Task<WakalaContract?> GetWithLedgerAsync(Guid id, CancellationToken cancellationToken = default)
        => await Set
            .Include(c => c.Terms)
            .Include(c => c.Transactions)
            .AsSplitQuery()
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<WakalaContract>> GetMaturingAsync(Guid tenantId, DateOnly before, CancellationToken cancellationToken = default)
        => await Set
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Status == WakalaContractStatus.Active && c.MaturityDate <= before)
            .OrderBy(c => c.MaturityDate)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Sequential reference in the form <c>WKL-{year}-{ordinal}</c>. Counting
    /// existing rows is adequate at this volume; swap for a database sequence
    /// if contract creation ever becomes highly concurrent.
    /// </summary>
    public async Task<string> NextReferenceAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var year = DateTime.UtcNow.Year;
        var prefix = $"WKL-{year}-";

        var count = await Set
            .IgnoreQueryFilters()
            .CountAsync(c => c.TenantId == tenantId && c.Reference.StartsWith(prefix), cancellationToken)
            .ConfigureAwait(false);

        return $"{prefix}{count + 1:D6}";
    }
}

public sealed class SupportTicketRepository(ApplicationDbContext context) : Repository<SupportTicket>(context), ISupportTicketRepository
{
    public async Task<SupportTicket?> GetByReferenceAsync(Guid tenantId, string reference, CancellationToken cancellationToken = default)
        => await Set
            .Include(t => t.Notes)
            .FirstOrDefaultAsync(t => t.TenantId == tenantId && t.Reference == reference.ToUpperInvariant(), cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<SupportTicket>> GetForCustomerAsync(Guid tenantId, Guid customerId, CancellationToken cancellationToken = default)
        => await Set
            .AsNoTracking()
            .Where(t => t.TenantId == tenantId && t.CustomerId == customerId)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<SupportTicket>> GetBreachingSlaAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;

        return await Set
            .AsNoTracking()
            .Where(t => t.TenantId == tenantId
                        && t.ResolvedAt == null
                        && t.SlaDueAt != null
                        && t.SlaDueAt < now)
            .OrderBy(t => t.SlaDueAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string> NextReferenceAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var year = DateTime.UtcNow.Year;
        var prefix = $"TKT-{year}-";

        var count = await Set
            .IgnoreQueryFilters()
            .CountAsync(t => t.TenantId == tenantId && t.Reference.StartsWith(prefix), cancellationToken)
            .ConfigureAwait(false);

        return $"{prefix}{count + 1:D6}";
    }
}

public sealed class WebhookSubscriptionRepository(ApplicationDbContext context)
    : Repository<WebhookSubscription>(context), IWebhookSubscriptionRepository
{
    /// <summary>
    /// Type matching is done in memory because the subscribed types are stored
    /// as a JSON array; the row count per tenant is small.
    /// </summary>
    public async Task<IReadOnlyList<WebhookSubscription>> GetSubscribersAsync(Guid tenantId, string eventType, CancellationToken cancellationToken = default)
    {
        var candidates = await Set
            .Where(s => s.TenantId == tenantId && s.IsActive)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return [.. candidates.Where(s => s.Handles(eventType))];
    }

    public async Task<IReadOnlyList<WebhookDelivery>> GetPendingDeliveriesAsync(int take, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;

        return await Context.WebhookDeliveries
            .Where(d => (d.Status == WebhookDeliveryStatus.Pending || d.Status == WebhookDeliveryStatus.Failed)
                        && d.NextAttemptAt != null
                        && d.NextAttemptAt <= now)
            .OrderBy(d => d.NextAttemptAt)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}

