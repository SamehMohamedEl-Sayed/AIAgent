using System.Collections.Concurrent;
using AgentSystem.Domain.Common;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Persistence;

/// <summary>
/// Transaction boundary over <see cref="ApplicationDbContext"/>.
///
/// Domain events are written to the outbox by an interceptor during
/// SaveChanges, then dispatched in-process here *after* the write succeeds, so
/// handlers observe committed state only.
/// </summary>
public sealed class UnitOfWork : IUnitOfWork, IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly IServiceProvider _services;
    private readonly ILogger<UnitOfWork> _logger;
    private readonly ConcurrentDictionary<Type, object> _repositories = new();

    private IDbContextTransaction? _transaction;

    public UnitOfWork(ApplicationDbContext context, IServiceProvider services, ILogger<UnitOfWork> logger)
    {
        _context = context;
        _services = services;
        _logger = logger;
    }

    public bool HasActiveTransaction => _transaction is not null;

    /// <summary>
    /// Returns the aggregate-specific repository when one is registered,
    /// otherwise a generic one. Instances are cached per unit of work so they
    /// all share the same change tracker.
    /// </summary>
    public IRepository<T> Repository<T>() where T : AggregateRoot
        => (IRepository<T>)_repositories.GetOrAdd(
            typeof(T),
            _ => _services.GetService<IRepository<T>>() ?? new Repository<T>(_context));

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var events = _context.ChangeTracker
            .Entries<IHasDomainEvents>()
            .SelectMany(e => e.Entity.DomainEvents)
            .ToArray();

        var affected = await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (events.Length > 0)
        {
            await DispatchAsync(events, cancellationToken).ConfigureAwait(false);
        }

        return affected;
    }

    public async Task<IDisposable> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is not null)
        {
            // Nested scopes join the outer transaction rather than opening a new one.
            return new NoOpTransactionScope();
        }

        // The in-memory provider has no transaction support; treat it as a no-op
        // so the same code path works in tests.
        if (!_context.Database.IsRelational())
        {
            return new NoOpTransactionScope();
        }

        _transaction = await _context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        return _transaction;
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (_transaction is not null)
            {
                await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await DisposeTransactionAsync().ConfigureAwait(false);
        }
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (_transaction is not null)
            {
                await _transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Tracked entities are now out of step with the database.
            _context.ChangeTracker.Clear();
            await DisposeTransactionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Publishes domain events to in-process MediatR handlers. Failures are
    /// logged rather than rethrown - the transaction has already committed, and
    /// the outbox row remains for the durable relay to retry.
    /// </summary>
    private async Task DispatchAsync(IReadOnlyList<IDomainEvent> events, CancellationToken cancellationToken)
    {
        var publisher = _services.GetService<MediatR.IPublisher>();
        if (publisher is null)
        {
            return;
        }

        foreach (var domainEvent in events)
        {
            try
            {
                await publisher.Publish(domainEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "In-process handler for {EventType} failed; the outbox will retry", domainEvent.EventType);
            }
        }
    }

    private async Task DisposeTransactionAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }
    }

    public void Dispose()
    {
        _transaction?.Dispose();
        _transaction = null;
    }

    private sealed class NoOpTransactionScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
