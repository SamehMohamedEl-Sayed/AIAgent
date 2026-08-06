using System.Text.Json;
using System.Text.RegularExpressions;
using AgentSystem.Domain.Common;
using AgentSystem.Domain.Exceptions;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.ValueObjects;

public sealed partial class Email : ValueObject
{
    private Email(string value) => Value = value;

    public string Value { get; }

    public string Domain => Value[(Value.IndexOf('@') + 1)..];

    public static Email Create(string value)
    {
        value = Guard.AgainstNullOrWhiteSpace(value).Trim().ToLowerInvariant();

        if (value.Length > 320 || !EmailPattern().IsMatch(value))
        {
            throw new DomainValidationException("email.invalid", $"'{value}' is not a valid e-mail address.");
        }

        return new Email(value);
    }

    public static bool TryCreate(string? value, out Email? email)
    {
        try
        {
            email = value is null ? null : Create(value);
            return email is not null;
        }
        catch (DomainValidationException)
        {
            email = null;
            return false;
        }
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Value;
    }

    public override string ToString() => Value;

    [GeneratedRegex(@"^[^@\s]+@[^@\s\.]+(\.[^@\s\.]+)+$")]
    private static partial Regex EmailPattern();
}

public sealed partial class PhoneNumber : ValueObject
{
    private PhoneNumber(string value) => Value = value;

    public string Value { get; }

    /// <summary>Accepts E.164 form; other input is normalised by stripping separators.</summary>
    public static PhoneNumber Create(string value)
    {
        value = Guard.AgainstNullOrWhiteSpace(value);
        var normalised = SeparatorPattern().Replace(value, string.Empty);

        if (!E164Pattern().IsMatch(normalised))
        {
            throw new DomainValidationException("phone.invalid", $"'{value}' is not a valid phone number.");
        }

        return new PhoneNumber(normalised);
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Value;
    }

    public override string ToString() => Value;

    [GeneratedRegex(@"[\s\-\(\)\.]")]
    private static partial Regex SeparatorPattern();

    [GeneratedRegex(@"^\+?[1-9]\d{6,14}$")]
    private static partial Regex E164Pattern();
}

public sealed class Money : ValueObject
{
    private Money(decimal amount, string currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public string Currency { get; }

    public static Money Zero(string currency = "SAR") => new(0m, Normalise(currency));

    public static Money Create(decimal amount, string currency = "SAR")
        => new(decimal.Round(amount, 4, MidpointRounding.ToEven), Normalise(currency));

    private static string Normalise(string currency)
    {
        currency = Guard.AgainstNullOrWhiteSpace(currency).Trim().ToUpperInvariant();
        if (currency.Length != 3)
        {
            throw new DomainValidationException("money.currency_invalid", "Currency must be a 3-letter ISO 4217 code.");
        }

        return currency;
    }

    public Money Add(Money other)
    {
        EnsureSameCurrency(other);
        return Create(Amount + other.Amount, Currency);
    }

    public Money Subtract(Money other)
    {
        EnsureSameCurrency(other);
        return Create(Amount - other.Amount, Currency);
    }

    public Money Multiply(decimal factor) => Create(Amount * factor, Currency);

    public Money Percentage(decimal percent) => Create(Amount * percent / 100m, Currency);

    public bool IsNegative => Amount < 0m;

    private void EnsureSameCurrency(Money other)
    {
        if (!string.Equals(Currency, other.Currency, StringComparison.Ordinal))
        {
            throw new DomainValidationException(
                "money.currency_mismatch",
                $"Cannot combine amounts in {Currency} and {other.Currency}.");
        }
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Amount;
        yield return Currency;
    }

    public override string ToString() => $"{Amount:0.####} {Currency}";
}

public sealed class Address : ValueObject
{
    private Address(string line1, string? line2, string city, string? region, string postalCode, string country)
    {
        Line1 = line1;
        Line2 = line2;
        City = city;
        Region = region;
        PostalCode = postalCode;
        Country = country;
    }

    public string Line1 { get; }
    public string? Line2 { get; }
    public string City { get; }
    public string? Region { get; }
    public string PostalCode { get; }
    public string Country { get; }

    public static Address Create(string line1, string city, string postalCode, string country, string? line2 = null, string? region = null)
        => new(
            Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(line1), 200),
            line2,
            Guard.AgainstNullOrWhiteSpace(city),
            region,
            Guard.AgainstNullOrWhiteSpace(postalCode),
            Guard.AgainstNullOrWhiteSpace(country));

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Line1;
        yield return Line2;
        yield return City;
        yield return Region;
        yield return PostalCode;
        yield return Country;
    }

    public override string ToString()
        => string.Join(", ", new[] { Line1, Line2, City, Region, PostalCode, Country }.Where(p => !string.IsNullOrWhiteSpace(p)));
}

/// <summary>
/// The tunable half of an agent definition: which model to call, how creative it
/// may be, how long it may run. Persisted as a JSON column so new keys can be
/// added without a migration - unknown keys land in <see cref="Extra"/>.
/// </summary>
public sealed class AgentConfiguration : ValueObject
{
    public const int MaxExtraKeys = 100;

    private readonly Dictionary<string, object?> _extra;

    private AgentConfiguration(
        string providerKey,
        string model,
        double temperature,
        int maxTokens,
        int timeoutSeconds,
        int maxRetries,
        bool streamingEnabled,
        bool memoryEnabled,
        int memoryWindow,
        string? systemPrompt,
        Dictionary<string, object?>? extra)
    {
        ProviderKey = providerKey;
        Model = model;
        Temperature = temperature;
        MaxTokens = maxTokens;
        TimeoutSeconds = timeoutSeconds;
        MaxRetries = maxRetries;
        StreamingEnabled = streamingEnabled;
        MemoryEnabled = memoryEnabled;
        MemoryWindow = memoryWindow;
        SystemPrompt = systemPrompt;
        _extra = extra ?? [];
    }

    /// <summary>Name of a provider registered in <c>AI:Providers</c> configuration.</summary>
    public string ProviderKey { get; }

    public string Model { get; }
    public double Temperature { get; }
    public int MaxTokens { get; }
    public int TimeoutSeconds { get; }
    public int MaxRetries { get; }
    public bool StreamingEnabled { get; }
    public bool MemoryEnabled { get; }

    /// <summary>How many prior messages are replayed into the prompt.</summary>
    public int MemoryWindow { get; }

    public string? SystemPrompt { get; }

    public IReadOnlyDictionary<string, object?> Extra => _extra;

    public static AgentConfiguration Default(string providerKey = "ollama", string model = "llama3.1")
        => new(providerKey, model, 0.2d, 2048, 120, 3, true, true, 20, null, null);

    public static AgentConfiguration Create(
        string providerKey,
        string model,
        double temperature = 0.2d,
        int maxTokens = 2048,
        int timeoutSeconds = 120,
        int maxRetries = 3,
        bool streamingEnabled = true,
        bool memoryEnabled = true,
        int memoryWindow = 20,
        string? systemPrompt = null,
        IDictionary<string, object?>? extra = null)
    {
        Guard.AgainstNullOrWhiteSpace(providerKey);
        Guard.AgainstNullOrWhiteSpace(model);
        Guard.AgainstOutOfRange(temperature, 0d, 2d);
        Guard.AgainstOutOfRange(maxTokens, 1, 1_000_000);
        Guard.AgainstOutOfRange(timeoutSeconds, 1, 3_600);
        Guard.AgainstOutOfRange(maxRetries, 0, 10);
        Guard.AgainstOutOfRange(memoryWindow, 0, 500);

        if (extra is { Count: > MaxExtraKeys })
        {
            throw new DomainValidationException("agent.config.too_many_keys",
                $"An agent configuration may not carry more than {MaxExtraKeys} custom keys.");
        }

        return new AgentConfiguration(
            providerKey.Trim(), model.Trim(), temperature, maxTokens, timeoutSeconds, maxRetries,
            streamingEnabled, memoryEnabled, memoryWindow, systemPrompt,
            extra is null ? null : new Dictionary<string, object?>(extra, StringComparer.OrdinalIgnoreCase));
    }

    public AgentConfiguration With(
        string? providerKey = null,
        string? model = null,
        double? temperature = null,
        int? maxTokens = null,
        int? timeoutSeconds = null,
        int? maxRetries = null,
        bool? streamingEnabled = null,
        bool? memoryEnabled = null,
        int? memoryWindow = null,
        string? systemPrompt = null,
        IDictionary<string, object?>? extra = null)
        => Create(
            providerKey ?? ProviderKey,
            model ?? Model,
            temperature ?? Temperature,
            maxTokens ?? MaxTokens,
            timeoutSeconds ?? TimeoutSeconds,
            maxRetries ?? MaxRetries,
            streamingEnabled ?? StreamingEnabled,
            memoryEnabled ?? MemoryEnabled,
            memoryWindow ?? MemoryWindow,
            systemPrompt ?? SystemPrompt,
            extra ?? _extra);

    /// <summary>Reads a custom key, coercing JSON-derived values to <typeparamref name="T"/>.</summary>
    public T? GetValue<T>(string key, T? fallback = default)
    {
        if (!_extra.TryGetValue(key, out var raw) || raw is null)
        {
            return fallback;
        }

        if (raw is T typed)
        {
            return typed;
        }

        try
        {
            if (raw is JsonElement element)
            {
                return element.Deserialize<T>();
            }

            return (T)Convert.ChangeType(raw, typeof(T));
        }
        catch (Exception e) when (e is InvalidCastException or FormatException or JsonException or OverflowException)
        {
            return fallback;
        }
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return ProviderKey;
        yield return Model;
        yield return Temperature;
        yield return MaxTokens;
        yield return TimeoutSeconds;
        yield return MaxRetries;
        yield return StreamingEnabled;
        yield return MemoryEnabled;
        yield return MemoryWindow;
        yield return SystemPrompt;
        foreach (var pair in _extra.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            yield return pair.Key;
            yield return pair.Value?.ToString();
        }
    }
}

/// <summary>An immutable, de-duplicated set of permission strings.</summary>
public sealed class PermissionSet : ValueObject
{
    private readonly HashSet<string> _permissions;

    private PermissionSet(HashSet<string> permissions) => _permissions = permissions;

    public IReadOnlyCollection<string> Values => _permissions;

    public int Count => _permissions.Count;

    public static PermissionSet Empty { get; } = new([]);

    public static PermissionSet Create(IEnumerable<string> permissions)
        => new(permissions
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal));

    public bool Contains(string permission)
        => _permissions.Contains(permission.Trim().ToLowerInvariant());

    public bool ContainsAny(IEnumerable<string> permissions) => permissions.Any(Contains);

    public bool ContainsAll(IEnumerable<string> permissions) => permissions.All(Contains);

    public PermissionSet Union(PermissionSet other) => Create(_permissions.Concat(other._permissions));

    public PermissionSet Except(PermissionSet other) => Create(_permissions.Except(other._permissions));

    protected override IEnumerable<object?> GetEqualityComponents()
        => _permissions.OrderBy(p => p, StringComparer.Ordinal);

    public override string ToString() => string.Join(", ", _permissions.OrderBy(p => p, StringComparer.Ordinal));
}
