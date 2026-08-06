using AgentSystem.Domain.Common;
using AgentSystem.Domain.Exceptions;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Tenancy;

/// <summary>
/// Aggregate root for an isolated customer. Every tenant-scoped entity carries
/// <c>TenantId</c> and is filtered by a global query filter, so a missing
/// tenant context yields an empty result rather than a cross-tenant leak.
/// </summary>
public sealed class Tenant : AggregateRoot
{
    private readonly Dictionary<string, string> _settings = new(StringComparer.OrdinalIgnoreCase);

    private Tenant()
    {
    }

    public string Name { get; private set; } = null!;

    /// <summary>URL-safe identifier used in host names and API paths.</summary>
    public string Slug { get; private set; } = null!;

    public bool IsActive { get; private set; }

    /// <summary>Requests per minute permitted across the whole tenant.</summary>
    public int RateLimitPerMinute { get; private set; }

    /// <summary>Hard ceiling on monthly model spend; zero disables the check.</summary>
    public decimal MonthlyTokenBudget { get; private set; }

    public decimal MonthToDateSpend { get; private set; }

    public string? DefaultProviderKey { get; private set; }

    /// <summary>Arbitrary per-tenant overrides, e.g. <c>ai.model.default</c>.</summary>
    public IReadOnlyDictionary<string, string> Settings => _settings;

    public static Tenant Create(string name, string slug, int rateLimitPerMinute = 600, decimal monthlyTokenBudget = 0m, string? defaultProviderKey = null)
        => new()
        {
            Name = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(name), 200).Trim(),
            Slug = Guard.AgainstNullOrWhiteSpace(slug).Trim().ToLowerInvariant(),
            IsActive = true,
            RateLimitPerMinute = Guard.AgainstOutOfRange(rateLimitPerMinute, 1, 1_000_000),
            MonthlyTokenBudget = Guard.AgainstNegative(monthlyTokenBudget),
            DefaultProviderKey = defaultProviderKey
        };

    public void SetSetting(string key, string value)
        => _settings[Guard.AgainstNullOrWhiteSpace(key)] = value;

    public string? GetSetting(string key) => _settings.GetValueOrDefault(key);

    public void SetRateLimit(int perMinute) => RateLimitPerMinute = Guard.AgainstOutOfRange(perMinute, 1, 1_000_000);

    public void SetBudget(decimal monthlyBudget) => MonthlyTokenBudget = Guard.AgainstNegative(monthlyBudget);

    /// <summary>Adds to month-to-date spend and rejects the charge if it would exceed the budget.</summary>
    public void RecordSpend(decimal amount)
    {
        if (amount <= 0m)
        {
            return;
        }

        if (MonthlyTokenBudget > 0m && MonthToDateSpend + amount > MonthlyTokenBudget)
        {
            throw new BusinessRuleViolationException(
                "tenant.budget_exceeded",
                $"The monthly budget of {MonthlyTokenBudget:0.##} for tenant '{Name}' would be exceeded.");
        }

        MonthToDateSpend += amount;
    }

    public void ResetMonthlySpend() => MonthToDateSpend = 0m;

    public void Deactivate() => IsActive = false;

    public void Activate() => IsActive = true;
}
