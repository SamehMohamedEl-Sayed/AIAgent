using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.Offline;

/// <summary>
/// Dedicated SQLite context for the durable offline queue.
///
/// It is deliberately separate from <c>ApplicationDbContext</c>: the queue must
/// survive the main database being unreachable, which is exactly the situation
/// it exists to handle.
/// </summary>
public sealed class OfflineQueueDbContext : DbContext
{
    public OfflineQueueDbContext(DbContextOptions<OfflineQueueDbContext> options) : base(options)
    {
    }

    public DbSet<QueuedAiRequest> QueuedRequests => Set<QueuedAiRequest>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var entity = modelBuilder.Entity<QueuedAiRequest>();

        entity.ToTable("QueuedAiRequests");
        entity.HasKey(q => q.Id);
        entity.Property(q => q.ProviderKey).HasMaxLength(50).IsRequired();
        entity.Property(q => q.PayloadJson).IsRequired();
        entity.Property(q => q.Priority).HasConversion<string>().HasMaxLength(20);
        entity.Property(q => q.Status).HasConversion<string>().HasMaxLength(20);
        entity.Property(q => q.LastError).HasMaxLength(2000);
        entity.Property(q => q.CorrelationId).HasMaxLength(100);

        // The dequeue query orders by status, then priority, then age.
        entity.HasIndex(q => new { q.Status, q.Priority, q.NextAttemptAt });
        entity.HasIndex(q => q.ExpiresAt);

        // The queue is always SQLite, which cannot sort or range-compare a
        // DateTimeOffset column. Ticks are stored instead.
        Persistence.SqliteConventions.StoreDateTimeOffsetsAsTicks(modelBuilder);
    }
}

/// <summary>
/// Priority queue with exponential backoff, a dead-letter state and TTL-based
/// expiry, persisted so that nothing is lost across a restart.
/// </summary>
public sealed class OfflineQueue : IOfflineQueue
{
    private readonly IDbContextFactory<OfflineQueueDbContext> _contextFactory;
    private readonly AIProviders.OfflineOptions _options;
    private readonly ILogger<OfflineQueue> _logger;

    public OfflineQueue(
        IDbContextFactory<OfflineQueueDbContext> contextFactory,
        IOptions<AIProviders.AiOptions> options,
        ILogger<OfflineQueue> logger)
    {
        _contextFactory = contextFactory;
        _options = options.Value.Offline;
        _logger = logger;
    }

    public async Task<Guid> EnqueueAsync(AIRequest request, string providerKey, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var item = QueuedAiRequest.Enqueue(
            providerKey,
            request.ToJson(),
            request.Priority,
            request.TenantId,
            request.AgentId,
            request.CorrelationId,
            _options.MaxQueueAttempts,
            TimeSpan.FromHours(_options.QueueTimeToLiveHours));

        context.QueuedRequests.Add(item);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Queued AI request {QueueItemId} for provider {ProviderKey} at {Priority} priority",
            item.Id, providerKey, request.Priority);

        return item.Id;
    }

    /// <summary>
    /// Claims a batch: rows are flipped to <see cref="QueuedRequestStatus.Processing"/>
    /// before being returned, so a second worker cannot pick up the same item.
    /// </summary>
    public async Task<IReadOnlyList<QueuedRequestSnapshot>> DequeueBatchAsync(int maxItems, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;

        var due = await context.QueuedRequests
            .Where(q => (q.Status == QueuedRequestStatus.Pending || q.Status == QueuedRequestStatus.Failed)
                        && (q.NextAttemptAt == null || q.NextAttemptAt <= now))
            .OrderByDescending(q => q.Priority)
            .ThenBy(q => q.EnqueuedAt)
            .Take(maxItems)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (due.Count == 0)
        {
            return [];
        }

        var claimed = new List<QueuedRequestSnapshot>(due.Count);

        foreach (var item in due)
        {
            if (item.IsExpired(now))
            {
                item.DeadLetter("The request expired before it could be processed.");
                continue;
            }

            item.BeginProcessing();

            var request = item.PayloadJson.FromJson<AIRequest>();
            if (request is null)
            {
                item.DeadLetter("The stored payload could not be deserialised.");
                continue;
            }

            claimed.Add(new QueuedRequestSnapshot(
                item.Id, item.ProviderKey, request, item.Priority, item.AttemptCount, item.EnqueuedAt));
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return claimed;
    }

    public async Task CompleteAsync(Guid queueItemId, AIResponse response, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var item = await context.QueuedRequests.FindAsync([queueItemId], cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        item.Complete(response.ToJson());
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Queued request {QueueItemId} completed", queueItemId);
    }

    public async Task FailAsync(Guid queueItemId, string error, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var item = await context.QueuedRequests.FindAsync([queueItemId], cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        item.Fail(error);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (item.Status == QueuedRequestStatus.DeadLettered)
        {
            _logger.LogError(
                "Queued request {QueueItemId} dead-lettered after {Attempts} attempts: {Error}",
                queueItemId, item.AttemptCount, error);
        }
    }

    public async Task<QueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var counts = await context.QueuedRequests
            .GroupBy(q => q.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var oldest = await context.QueuedRequests
            .Where(q => q.Status == QueuedRequestStatus.Pending)
            .OrderBy(q => q.EnqueuedAt)
            .Select(q => (DateTimeOffset?)q.EnqueuedAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        int CountOf(QueuedRequestStatus status) => counts.FirstOrDefault(c => c.Status == status)?.Count ?? 0;

        return new QueueStatistics(
            CountOf(QueuedRequestStatus.Pending),
            CountOf(QueuedRequestStatus.Processing),
            CountOf(QueuedRequestStatus.Failed),
            CountOf(QueuedRequestStatus.DeadLettered),
            oldest);
    }

    public async Task<int> ReplayDeadLetterAsync(int maxItems, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var items = await context.QueuedRequests
            .Where(q => q.Status == QueuedRequestStatus.DeadLettered)
            .OrderBy(q => q.EnqueuedAt)
            .Take(maxItems)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var item in items)
        {
            item.Requeue();
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (items.Count > 0)
        {
            _logger.LogInformation("Replayed {Count} dead-lettered request(s)", items.Count);
        }

        return items.Count;
    }

    /// <summary>Removes completed and expired rows so the local database does not grow without bound.</summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var completedCutoff = now.AddDays(-7);

        var removed = await context.QueuedRequests
            .Where(q => (q.Status == QueuedRequestStatus.Completed && q.CompletedAt != null && q.CompletedAt < completedCutoff)
                        || (q.ExpiresAt != null && q.ExpiresAt < now && q.Status != QueuedRequestStatus.Processing))
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        if (removed > 0)
        {
            _logger.LogInformation("Purged {Count} queue row(s)", removed);
        }

        return removed;
    }
}
