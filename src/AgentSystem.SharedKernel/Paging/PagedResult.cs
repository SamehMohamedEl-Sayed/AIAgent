namespace AgentSystem.SharedKernel.Paging;

/// <summary>Request half of the paging contract. Page numbers are 1-based.</summary>
public sealed record PageRequest
{
    public const int MaxPageSize = 200;
    public const int DefaultPageSize = 25;

    public PageRequest(int page = 1, int pageSize = DefaultPageSize, string? sortBy = null, bool descending = false)
    {
        Page = page < 1 ? 1 : page;
        PageSize = pageSize is < 1 or > MaxPageSize ? DefaultPageSize : pageSize;
        SortBy = sortBy;
        Descending = descending;
    }

    public int Page { get; init; }
    public int PageSize { get; init; }
    public string? SortBy { get; init; }
    public bool Descending { get; init; }

    public int Skip => (Page - 1) * PageSize;
    public int Take => PageSize;
}

public sealed class PagedResult<T>
{
    public PagedResult(IReadOnlyList<T> items, int totalCount, int page, int pageSize)
    {
        Items = items;
        TotalCount = totalCount;
        Page = page;
        PageSize = pageSize;
    }

    public IReadOnlyList<T> Items { get; }
    public int TotalCount { get; }
    public int Page { get; }
    public int PageSize { get; }
    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
    public bool HasPrevious => Page > 1;
    public bool HasNext => Page < TotalPages;

    public static PagedResult<T> Empty(int pageSize = PageRequest.DefaultPageSize)
        => new([], 0, 1, pageSize);

    public PagedResult<TOut> Map<TOut>(Func<T, TOut> selector)
        => new([.. Items.Select(selector)], TotalCount, Page, PageSize);
}
