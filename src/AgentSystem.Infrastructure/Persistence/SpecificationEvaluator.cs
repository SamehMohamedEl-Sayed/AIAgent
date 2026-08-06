using AgentSystem.Domain.Specifications;
using Microsoft.EntityFrameworkCore;

namespace AgentSystem.Infrastructure.Persistence;

/// <summary>
/// Translates a <see cref="ISpecification{T}"/> into an EF query. Keeping the
/// translation here means specifications stay persistence-ignorant and can also
/// be evaluated in memory by tests.
/// </summary>
public static class SpecificationEvaluator
{
    public static IQueryable<T> Apply<T>(IQueryable<T> source, ISpecification<T> specification, bool ignorePaging = false)
        where T : class
    {
        var query = source;

        if (specification.IncludeSoftDeleted)
        {
            query = query.IgnoreQueryFilters();
        }

        if (specification.Criteria is not null)
        {
            query = query.Where(specification.Criteria);
        }

        query = specification.Includes.Aggregate(query, (current, include) => current.Include(include));
        query = specification.IncludeStrings.Aggregate(query, (current, include) => current.Include(include));

        if (specification.OrderBy is not null)
        {
            query = query.OrderBy(specification.OrderBy);
        }
        else if (specification.OrderByDescending is not null)
        {
            query = query.OrderByDescending(specification.OrderByDescending);
        }

        // Split queries avoid the cartesian explosion that a single query
        // produces when several collection navigations are included together.
        if (specification.AsSplitQuery)
        {
            query = query.AsSplitQuery();
        }

        if (specification.AsNoTracking)
        {
            query = query.AsNoTracking();
        }

        if (ignorePaging)
        {
            return query;
        }

        if (specification.Skip is { } skip)
        {
            query = query.Skip(skip);
        }

        if (specification.Take is { } take)
        {
            query = query.Take(take);
        }

        return query;
    }
}
