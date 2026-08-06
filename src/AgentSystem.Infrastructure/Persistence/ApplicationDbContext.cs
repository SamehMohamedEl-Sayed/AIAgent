using AgentSystem.Domain.Common;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Audit;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Tenancy;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.SharedKernel.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace AgentSystem.Infrastructure.Persistence;

/// <summary>
/// The write model. Two global query filters are applied to every applicable
/// entity:
///
/// * soft delete - rows flagged deleted are invisible unless a specification
///   opts in via <c>IncludeSoftDeleted</c>;
/// * multi-tenancy - rows belonging to another tenant are never returned.
///
/// Both are expressed as EF global filters so a forgotten <c>Where</c> clause
/// cannot leak data.
/// </summary>
public sealed class ApplicationDbContext : DbContext
{
    private readonly ITenantContext? _tenantContext;

    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, ITenantContext tenantContext)
        : base(options)
        => _tenantContext = tenantContext;

    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentCapability> AgentCapabilities => Set<AgentCapability>();
    public DbSet<AgentExecution> AgentExecutions => Set<AgentExecution>();
    public DbSet<AgentDataSource> AgentDataSources => Set<AgentDataSource>();

    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();

    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<WakalaContract> WakalaContracts => Set<WakalaContract>();
    public DbSet<WakalaTerm> WakalaTerms => Set<WakalaTerm>();
    public DbSet<WakalaTransaction> WakalaTransactions => Set<WakalaTransaction>();

    public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
    public DbSet<TicketNote> TicketNotes => Set<TicketNote>();

    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<SecurityEvent> SecurityEvents => Set<SecurityEvent>();

    /// <summary>Tenant the filters resolve against; null disables tenant filtering.</summary>
    public Guid? CurrentTenantId => _tenantContext is { IsAmbientFilterDisabled: false } ? _tenantContext.TenantId : null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

        ApplyGlobalFilters(modelBuilder);

        if (Database.IsSqlite())
        {
            SqliteConventions.StoreDateTimeOffsetsAsTicks(modelBuilder);
        }
    }

    /// <summary>
    /// Filters are compiled into every query for the entity type. The tenant
    /// comparison tolerates a null ambient tenant so background jobs and the
    /// seeder can still read.
    /// </summary>
    private void ApplyGlobalFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var clrType = entityType.ClrType;

            var isSoftDeletable = typeof(ISoftDeletable).IsAssignableFrom(clrType);
            var isTenantScoped = typeof(ITenantScoped).IsAssignableFrom(clrType);

            if (!isSoftDeletable && !isTenantScoped)
            {
                continue;
            }

            var parameter = System.Linq.Expressions.Expression.Parameter(clrType, "e");
            System.Linq.Expressions.Expression? body = null;

            if (isSoftDeletable)
            {
                var isDeleted = System.Linq.Expressions.Expression.Property(parameter, nameof(ISoftDeletable.IsDeleted));
                body = System.Linq.Expressions.Expression.Not(isDeleted);
            }

            if (isTenantScoped)
            {
                // e.TenantId == CurrentTenantId || CurrentTenantId == null
                var contextConstant = System.Linq.Expressions.Expression.Constant(this);
                var currentTenant = System.Linq.Expressions.Expression.Property(contextConstant, nameof(CurrentTenantId));
                var tenantProperty = System.Linq.Expressions.Expression.Property(parameter, nameof(ITenantScoped.TenantId));

                var matches = System.Linq.Expressions.Expression.Equal(
                    System.Linq.Expressions.Expression.Convert(tenantProperty, typeof(Guid?)),
                    currentTenant);

                var noTenant = System.Linq.Expressions.Expression.Equal(
                    currentTenant,
                    System.Linq.Expressions.Expression.Constant(null, typeof(Guid?)));

                var tenantFilter = System.Linq.Expressions.Expression.OrElse(matches, noTenant);

                body = body is null
                    ? tenantFilter
                    : System.Linq.Expressions.Expression.AndAlso(body, tenantFilter);
            }

            if (body is not null)
            {
                modelBuilder.Entity(clrType).HasQueryFilter(System.Linq.Expressions.Expression.Lambda(body, parameter));
            }
        }
    }

    /// <summary>
    /// Collects domain events from tracked aggregates so the interceptor can
    /// write them to the outbox in the same transaction.
    /// </summary>
    public IReadOnlyList<IDomainEvent> CollectDomainEvents()
    {
        var aggregates = ChangeTracker
            .Entries<IHasDomainEvents>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToArray();

        var events = aggregates.SelectMany(a => a.DomainEvents).ToArray();

        foreach (var aggregate in aggregates)
        {
            aggregate.ClearDomainEvents();
        }

        return events;
    }
}
