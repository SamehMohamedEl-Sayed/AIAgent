using AgentSystem.Domain.Common;
using AgentSystem.Domain.Specifications;
using AgentSystem.SharedKernel.Paging;
using Microsoft.EntityFrameworkCore;

namespace AgentSystem.Infrastructure.Persistence.Repositories;

/// <summary>
/// Generic EF Core repository over an aggregate root. It deliberately does not
/// call <c>SaveChanges</c> - committing is the unit of work's job, so several
/// repository calls can share one transaction.
/// </summary>
public class Repository<T> : Domain.Interfaces.IRepository<T> where T : AggregateRoot
{
    public Repository(ApplicationDbContext context)
    {
        Context = context;
        Set = context.Set<T>();
    }

    protected ApplicationDbContext Context { get; }

    protected DbSet<T> Set { get; }

    public virtual async Task<T?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => await Set.FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);

    public virtual async Task<T?> FirstOrDefaultAsync(ISpecification<T> specification, CancellationToken cancellationToken = default)
        => await ApplySpecification(specification).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public virtual async Task<IReadOnlyList<T>> ListAsync(ISpecification<T> specification, CancellationToken cancellationToken = default)
        => await ApplySpecification(specification).ToListAsync(cancellationToken).ConfigureAwait(false);

    public virtual async Task<IReadOnlyList<T>> ListAllAsync(CancellationToken cancellationToken = default)
        => await Set.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Counts against the unpaged query, then applies paging to the data query,
    /// so the total is the count of everything matching the filter.
    /// </summary>
    public virtual async Task<PagedResult<T>> PageAsync(ISpecification<T> specification, PageRequest page, CancellationToken cancellationToken = default)
    {
        var filtered = ApplySpecification(specification, ignorePaging: true);
        var total = await filtered.CountAsync(cancellationToken).ConfigureAwait(false);

        var items = await filtered
            .Skip(page.Skip)
            .Take(page.Take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new PagedResult<T>(items, total, page.Page, page.PageSize);
    }

    public virtual async Task<int> CountAsync(ISpecification<T>? specification = null, CancellationToken cancellationToken = default)
        => specification is null
            ? await Set.CountAsync(cancellationToken).ConfigureAwait(false)
            : await ApplySpecification(specification, ignorePaging: true).CountAsync(cancellationToken).ConfigureAwait(false);

    public virtual async Task<bool> AnyAsync(ISpecification<T> specification, CancellationToken cancellationToken = default)
        => await ApplySpecification(specification, ignorePaging: true).AnyAsync(cancellationToken).ConfigureAwait(false);

    public virtual async Task<T> AddAsync(T entity, CancellationToken cancellationToken = default)
    {
        await Set.AddAsync(entity, cancellationToken).ConfigureAwait(false);
        return entity;
    }

    public virtual async Task AddRangeAsync(IEnumerable<T> entities, CancellationToken cancellationToken = default)
        => await Set.AddRangeAsync(entities, cancellationToken).ConfigureAwait(false);

    public virtual void Update(T entity) => Set.Update(entity);

    /// <summary>
    /// For soft-deletable aggregates the audit interceptor rewrites this into a
    /// flag update; the row is never physically removed.
    /// </summary>
    public virtual void Remove(T entity) => Set.Remove(entity);

    public virtual void RemoveRange(IEnumerable<T> entities) => Set.RemoveRange(entities);

    protected IQueryable<T> ApplySpecification(ISpecification<T> specification, bool ignorePaging = false)
        => SpecificationEvaluator.Apply(Set.AsQueryable(), specification, ignorePaging);
}
