using System.Text.Json;
using AgentSystem.Domain.Common;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentSystem.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Transactional outbox. Domain events raised by aggregates are serialised into
/// <see cref="OutboxMessage"/> rows inside the *same* SaveChanges as the state
/// change, so an event can never be published for a transaction that rolled
/// back, nor lost for one that committed.
///
/// A background relay drains the table onto the message bus and the webhook
/// dispatcher, giving at-least-once delivery.
/// </summary>
public sealed class OutboxInterceptor : SaveChangesInterceptor
{
    private readonly ICorrelationContext _correlation;
    private readonly ICurrentUser _currentUser;

    public OutboxInterceptor(ICorrelationContext correlation, ICurrentUser currentUser)
    {
        _correlation = correlation;
        _currentUser = currentUser;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Capture(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    private void Capture(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var aggregates = context.ChangeTracker
            .Entries<IHasDomainEvents>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToArray();

        if (aggregates.Length == 0)
        {
            return;
        }

        var messages = new List<OutboxMessage>();

        foreach (var aggregate in aggregates)
        {
            foreach (var domainEvent in aggregate.DomainEvents)
            {
                messages.Add(OutboxMessage.From(
                    domainEvent.EventType,
                    Serialise(domainEvent),
                    aggregate is ITenantScoped scoped ? scoped.TenantId : _currentUser.TenantId,
                    _correlation.CorrelationId,
                    domainEvent.OccurredOn));
            }

            // Cleared here so a retried SaveChanges does not duplicate rows.
            aggregate.ClearDomainEvents();
        }

        context.Set<OutboxMessage>().AddRange(messages);
    }

    private static string Serialise(IDomainEvent domainEvent)
        => JsonSerializer.Serialize(domainEvent, domainEvent.GetType(), JsonDefaults.Options);
}
