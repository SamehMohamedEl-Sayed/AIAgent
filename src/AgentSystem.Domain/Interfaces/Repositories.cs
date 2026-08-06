using AgentSystem.Domain.Common;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Tenancy;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.Domain.Specifications;
using AgentSystem.SharedKernel.Paging;

namespace AgentSystem.Domain.Interfaces;

/// <summary>
/// Generic repository over an aggregate root. Only roots get repositories -
/// child entities are reached through their root so the aggregate stays the
/// unit of consistency.
/// </summary>
public interface IRepository<T> where T : AggregateRoot
{
    Task<T?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<T?> FirstOrDefaultAsync(ISpecification<T> specification, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<T>> ListAsync(ISpecification<T> specification, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<T>> ListAllAsync(CancellationToken cancellationToken = default);

    Task<PagedResult<T>> PageAsync(ISpecification<T> specification, PageRequest page, CancellationToken cancellationToken = default);

    Task<int> CountAsync(ISpecification<T>? specification = null, CancellationToken cancellationToken = default);

    Task<bool> AnyAsync(ISpecification<T> specification, CancellationToken cancellationToken = default);

    Task<T> AddAsync(T entity, CancellationToken cancellationToken = default);

    Task AddRangeAsync(IEnumerable<T> entities, CancellationToken cancellationToken = default);

    void Update(T entity);

    void Remove(T entity);

    void RemoveRange(IEnumerable<T> entities);
}

/// <summary>
/// Transaction boundary. <see cref="SaveChangesAsync"/> commits state *and*
/// dispatches the domain events captured on the tracked aggregates.
/// </summary>
public interface IUnitOfWork
{
    IRepository<T> Repository<T>() where T : AggregateRoot;

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    Task<IDisposable> BeginTransactionAsync(CancellationToken cancellationToken = default);

    Task CommitAsync(CancellationToken cancellationToken = default);

    Task RollbackAsync(CancellationToken cancellationToken = default);

    /// <summary>True while an explicit transaction is open on this unit of work.</summary>
    bool HasActiveTransaction { get; }
}

// ---------------------------------------------------------------------------
// Aggregate-specific repositories - add query methods that cannot be expressed
// cleanly as a specification, or that need provider-specific features.
// ---------------------------------------------------------------------------

public interface IAgentRepository : IRepository<Agent>
{
    Task<Agent?> GetWithCapabilitiesAsync(Guid id, CancellationToken cancellationToken = default);

    Task<Agent?> GetByNameAsync(Guid tenantId, string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Agent>> GetEnabledAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentExecution>> GetRecentExecutionsAsync(Guid agentId, int take, CancellationToken cancellationToken = default);
}

public interface IConversationRepository : IRepository<Conversation>
{
    Task<Conversation?> GetWithMessagesAsync(Guid id, int maxMessages, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Conversation>> GetForUserAsync(Guid userId, int take, CancellationToken cancellationToken = default);
}

public interface IDocumentRepository : IRepository<Document>
{
    Task<Document?> GetByContentHashAsync(Guid tenantId, string contentHash, CancellationToken cancellationToken = default);

    /// <summary>Keyword (non-vector) search, used as the lexical half of hybrid retrieval.</summary>
    Task<IReadOnlyList<DocumentChunk>> SearchTextAsync(Guid tenantId, string query, int take, CancellationToken cancellationToken = default);
}

public interface IUserRepository : IRepository<User>
{
    Task<User?> GetByEmailAsync(string email, CancellationToken cancellationToken = default);

    Task<User?> GetWithRolesAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Role>> GetRolesForUserAsync(Guid userId, CancellationToken cancellationToken = default);
}

public interface IRoleRepository : IRepository<Role>
{
    Task<Role?> GetByNameAsync(Guid tenantId, string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Role>> GetAllForTenantAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

public interface IApiKeyRepository : IRepository<ApiKey>
{
    Task<ApiKey?> FindByPrefixAsync(string prefix, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApiKey>> GetExpiringAsync(DateTimeOffset before, CancellationToken cancellationToken = default);
}

public interface ITenantRepository : IRepository<Tenant>
{
    Task<Tenant?> GetBySlugAsync(string slug, CancellationToken cancellationToken = default);
}

public interface IWakalaContractRepository : IRepository<WakalaContract>
{
    Task<WakalaContract?> GetByReferenceAsync(Guid tenantId, string reference, CancellationToken cancellationToken = default);

    Task<WakalaContract?> GetWithLedgerAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WakalaContract>> GetMaturingAsync(Guid tenantId, DateOnly before, CancellationToken cancellationToken = default);

    Task<string> NextReferenceAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

public interface ISupportTicketRepository : IRepository<SupportTicket>
{
    Task<SupportTicket?> GetByReferenceAsync(Guid tenantId, string reference, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SupportTicket>> GetForCustomerAsync(Guid tenantId, Guid customerId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SupportTicket>> GetBreachingSlaAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<string> NextReferenceAsync(Guid tenantId, CancellationToken cancellationToken = default);
}

public interface IWebhookSubscriptionRepository : IRepository<WebhookSubscription>
{
    Task<IReadOnlyList<WebhookSubscription>> GetSubscribersAsync(Guid tenantId, string eventType, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WebhookDelivery>> GetPendingDeliveriesAsync(int take, CancellationToken cancellationToken = default);
}
