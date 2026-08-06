using System.Linq.Expressions;

namespace AgentSystem.Domain.Specifications;

/// <summary>
/// A reusable, composable query description. The domain states *what* it wants;
/// the infrastructure's <c>SpecificationEvaluator</c> decides how to translate
/// it into a provider query. This keeps LINQ-to-Entities out of the domain.
/// </summary>
public interface ISpecification<T>
{
    Expression<Func<T, bool>>? Criteria { get; }

    IReadOnlyList<Expression<Func<T, object>>> Includes { get; }

    IReadOnlyList<string> IncludeStrings { get; }

    Expression<Func<T, object>>? OrderBy { get; }

    Expression<Func<T, object>>? OrderByDescending { get; }

    int? Skip { get; }

    int? Take { get; }

    /// <summary>Disables change tracking - use for read-only projections.</summary>
    bool AsNoTracking { get; }

    /// <summary>Splits collection includes into separate SQL queries, avoiding cartesian explosion.</summary>
    bool AsSplitQuery { get; }

    /// <summary>Bypasses the soft-delete global filter.</summary>
    bool IncludeSoftDeleted { get; }
}

public abstract class Specification<T> : ISpecification<T>
{
    private readonly List<Expression<Func<T, object>>> _includes = [];
    private readonly List<string> _includeStrings = [];

    protected Specification()
    {
    }

    protected Specification(Expression<Func<T, bool>> criteria) => Criteria = criteria;

    public Expression<Func<T, bool>>? Criteria { get; private set; }

    public IReadOnlyList<Expression<Func<T, object>>> Includes => _includes;

    public IReadOnlyList<string> IncludeStrings => _includeStrings;

    public Expression<Func<T, object>>? OrderBy { get; private set; }

    public Expression<Func<T, object>>? OrderByDescending { get; private set; }

    public int? Skip { get; private set; }

    public int? Take { get; private set; }

    public bool AsNoTracking { get; private set; }

    public bool AsSplitQuery { get; private set; }

    public bool IncludeSoftDeleted { get; private set; }

    protected void Where(Expression<Func<T, bool>> criteria)
        => Criteria = Criteria is null ? criteria : Criteria.AndAlso(criteria);

    protected void AddInclude(Expression<Func<T, object>> include) => _includes.Add(include);

    protected void AddInclude(string includeString) => _includeStrings.Add(includeString);

    protected void ApplyOrderBy(Expression<Func<T, object>> orderBy) => OrderBy = orderBy;

    protected void ApplyOrderByDescending(Expression<Func<T, object>> orderBy) => OrderByDescending = orderBy;

    protected void ApplyPaging(int skip, int take)
    {
        Skip = skip;
        Take = take;
    }

    protected void UseNoTracking() => AsNoTracking = true;

    protected void UseSplitQuery() => AsSplitQuery = true;

    protected void IncludeDeleted() => IncludeSoftDeleted = true;

    /// <summary>In-memory evaluation - handy for unit tests and for filtering cached collections.</summary>
    public bool IsSatisfiedBy(T entity) => Criteria is null || Criteria.Compile()(entity);
}

/// <summary>Boolean combinators for criteria expressions, with parameter rebinding.</summary>
public static class ExpressionExtensions
{
    public static Expression<Func<T, bool>> AndAlso<T>(this Expression<Func<T, bool>> left, Expression<Func<T, bool>> right)
        => Combine(left, right, Expression.AndAlso);

    public static Expression<Func<T, bool>> OrElse<T>(this Expression<Func<T, bool>> left, Expression<Func<T, bool>> right)
        => Combine(left, right, Expression.OrElse);

    public static Expression<Func<T, bool>> Not<T>(this Expression<Func<T, bool>> expression)
        => Expression.Lambda<Func<T, bool>>(Expression.Not(expression.Body), expression.Parameters);

    private static Expression<Func<T, bool>> Combine<T>(
        Expression<Func<T, bool>> left,
        Expression<Func<T, bool>> right,
        Func<Expression, Expression, BinaryExpression> merge)
    {
        var parameter = Expression.Parameter(typeof(T), "x");
        var leftBody = new ReplaceParameterVisitor(left.Parameters[0], parameter).Visit(left.Body)!;
        var rightBody = new ReplaceParameterVisitor(right.Parameters[0], parameter).Visit(right.Body)!;
        return Expression.Lambda<Func<T, bool>>(merge(leftBody, rightBody), parameter);
    }

    private sealed class ReplaceParameterVisitor(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
