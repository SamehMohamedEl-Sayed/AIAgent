using System.Text.Json;
using AgentSystem.Domain.Common;
using AgentSystem.Domain.Entities.Audit;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentSystem.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Stamps audit fields, converts hard deletes of soft-deletable entities into
/// flag updates, and writes an <see cref="AuditEntry"/> row for every change.
///
/// Running this as an interceptor rather than in application code means the
/// trail cannot be bypassed by forgetting a call.
/// </summary>
public sealed class AuditInterceptor : SaveChangesInterceptor
{
    /// <summary>
    /// Property names never copied into the audit trail, because their values
    /// are secrets or noise.
    /// </summary>
    private static readonly HashSet<string> RedactedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "PasswordHash", "KeyHash", "SecretCipher", "MfaSecret", "Embedding", "RowVersion"
    };

    /// <summary>Entities that would recurse if audited - the trail itself.</summary>
    private static readonly HashSet<Type> ExcludedTypes = [typeof(AuditEntry), typeof(SecurityEvent), typeof(Domain.Entities.Integration.OutboxMessage)];

    private readonly ICurrentUser _currentUser;
    private readonly ICorrelationContext _correlation;
    private readonly IDateTimeProvider _clock;

    public AuditInterceptor(ICurrentUser currentUser, ICorrelationContext correlation, IDateTimeProvider clock)
    {
        _currentUser = currentUser;
        _correlation = correlation;
        _clock = clock;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null)
        {
            Apply(eventData.Context);
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null)
        {
            Apply(eventData.Context);
        }

        return base.SavingChanges(eventData, result);
    }

    private void Apply(DbContext context)
    {
        var now = _clock.UtcNow;
        var userId = _currentUser.UserId;

        context.ChangeTracker.DetectChanges();

        var auditEntries = new List<AuditEntry>();

        foreach (var entry in context.ChangeTracker.Entries().ToArray())
        {
            if (entry.State is EntityState.Detached or EntityState.Unchanged)
            {
                continue;
            }

            StampAuditFields(entry, now, userId);
            ConvertToSoftDelete(entry, now, userId);

            if (ExcludedTypes.Contains(entry.Entity.GetType()))
            {
                continue;
            }

            var auditEntry = BuildAuditEntry(entry, now, userId);
            if (auditEntry is not null)
            {
                auditEntries.Add(auditEntry);
            }
        }

        if (auditEntries.Count > 0)
        {
            context.Set<AuditEntry>().AddRange(auditEntries);
        }
    }

    private static void StampAuditFields(EntityEntry entry, DateTimeOffset now, Guid? userId)
    {
        if (entry.Entity is not IAuditable auditable)
        {
            return;
        }

        switch (entry.State)
        {
            case EntityState.Added:
                auditable.CreatedAt = now;
                auditable.CreatedBy = userId;
                break;

            case EntityState.Modified:
                auditable.ModifiedAt = now;
                auditable.ModifiedBy = userId;

                // Creation metadata is immutable once written.
                entry.Property(nameof(IAuditable.CreatedAt)).IsModified = false;
                entry.Property(nameof(IAuditable.CreatedBy)).IsModified = false;
                break;
        }
    }

    /// <summary>Rewrites a delete of a soft-deletable entity as an update.</summary>
    private static void ConvertToSoftDelete(EntityEntry entry, DateTimeOffset now, Guid? userId)
    {
        if (entry.State != EntityState.Deleted || entry.Entity is not ISoftDeletable deletable)
        {
            return;
        }

        entry.State = EntityState.Modified;
        deletable.IsDeleted = true;
        deletable.DeletedAt = now;
        deletable.DeletedBy = userId;
    }

    private AuditEntry? BuildAuditEntry(EntityEntry entry, DateTimeOffset now, Guid? userId)
    {
        var operation = entry.State switch
        {
            EntityState.Added => "Insert",
            EntityState.Modified => "Update",
            EntityState.Deleted => "Delete",
            _ => null
        };

        if (operation is null)
        {
            return null;
        }

        var oldValues = new Dictionary<string, object?>();
        var newValues = new Dictionary<string, object?>();
        var changedColumns = new List<string>();

        foreach (var property in entry.Properties)
        {
            var name = property.Metadata.Name;

            if (RedactedProperties.Contains(name))
            {
                continue;
            }

            switch (entry.State)
            {
                case EntityState.Added:
                    newValues[name] = property.CurrentValue;
                    break;

                case EntityState.Deleted:
                    oldValues[name] = property.OriginalValue;
                    break;

                case EntityState.Modified when property.IsModified &&
                                               !Equals(property.OriginalValue, property.CurrentValue):
                    changedColumns.Add(name);
                    oldValues[name] = property.OriginalValue;
                    newValues[name] = property.CurrentValue;
                    break;
            }
        }

        // A "modified" entry whose values did not actually change is noise.
        if (entry.State == EntityState.Modified && changedColumns.Count == 0)
        {
            return null;
        }

        var key = entry.Properties.FirstOrDefault(p => p.Metadata.IsPrimaryKey())?.CurrentValue?.ToString();

        return new AuditEntry
        {
            TenantId = entry.Entity is ITenantScoped scoped ? scoped.TenantId : _currentUser.TenantId,
            EntityName = entry.Entity.GetType().Name,
            EntityId = key ?? "unknown",
            Operation = operation,
            OldValues = oldValues.Count == 0 ? null : Serialise(oldValues),
            NewValues = newValues.Count == 0 ? null : Serialise(newValues),
            ChangedColumns = changedColumns.Count == 0 ? null : string.Join(',', changedColumns),
            UserId = userId,
            UserName = _currentUser.UserName,
            IpAddress = _currentUser.IpAddress,
            CorrelationId = _correlation.CorrelationId,
            OccurredAt = now
        };
    }

    private static string Serialise(Dictionary<string, object?> values)
    {
        try
        {
            return JsonSerializer.Serialize(values, JsonDefaults.Options).MaskSensitive();
        }
        catch (NotSupportedException)
        {
            // Some CLR values (streams, delegates) are not serialisable; record
            // the shape rather than failing the whole save.
            return JsonSerializer.Serialize(
                values.ToDictionary(p => p.Key, p => p.Value?.GetType().Name),
                JsonDefaults.Options);
        }
    }
}
