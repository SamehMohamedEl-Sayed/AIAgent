using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentSystem.SharedKernel.Extensions;

public static class StringExtensions
{
    public static bool IsNullOrWhiteSpace(this string? value) => string.IsNullOrWhiteSpace(value);

    public static string Truncate(this string value, int maxLength, string suffix = "...")
        => value.Length <= maxLength ? value : value[..Math.Max(0, maxLength - suffix.Length)] + suffix;

    /// <summary>Stable SHA-256 hex digest - used for cache keys and idempotency.</summary>
    public static string ToSha256(this string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>
    /// Replaces obvious secrets in free text before it reaches a log sink.
    /// The patterns are deliberately broad; extend them per deployment.
    /// </summary>
    public static string MaskSensitive(this string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        value = SensitivePatterns.BearerToken().Replace(value, "Bearer ***");
        value = SensitivePatterns.ApiKeyLike().Replace(value, "$1***");
        value = SensitivePatterns.Email().Replace(value, m => Mask(m.Value, 2));
        value = SensitivePatterns.LongDigits().Replace(value, m => Mask(m.Value, 0, 4));
        return value;
    }

    private static string Mask(string value, int keepStart, int keepEnd = 0)
    {
        if (value.Length <= keepStart + keepEnd)
        {
            return new string('*', value.Length);
        }

        return value[..keepStart] + new string('*', value.Length - keepStart - keepEnd) +
               (keepEnd > 0 ? value[^keepEnd..] : string.Empty);
    }

    public static string ToSnakeCase(this string value)
        => SensitivePatterns.CamelBoundary().Replace(value, "$1_$2").ToLowerInvariant();

    public static T? FromJson<T>(this string json, JsonSerializerOptions? options = null)
        => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, options ?? JsonDefaults.Options);

    public static string ToJson<T>(this T value, JsonSerializerOptions? options = null)
        => JsonSerializer.Serialize(value, options ?? JsonDefaults.Options);
}

internal static partial class SensitivePatterns
{
    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-\._~\+/]+=*", RegexOptions.IgnoreCase)]
    internal static partial Regex BearerToken();

    [GeneratedRegex(@"(""?(?:api[_-]?key|apikey|password|secret|token|authorization)""?\s*[:=]\s*""?)[^""\s,}]+", RegexOptions.IgnoreCase)]
    internal static partial Regex ApiKeyLike();

    [GeneratedRegex(@"[\w\.\-]+@[\w\.\-]+\.\w+")]
    internal static partial Regex Email();

    [GeneratedRegex(@"\b\d{12,19}\b")]
    internal static partial Regex LongDigits();

    [GeneratedRegex(@"([a-z0-9])([A-Z])")]
    internal static partial Regex CamelBoundary();
}

/// <summary>Single JSON configuration used across serialization boundaries.</summary>
public static class JsonDefaults
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    public static JsonSerializerOptions Indented { get; } = new(Options) { WriteIndented = true };
}

public static class EnumerableExtensions
{
    public static IEnumerable<IReadOnlyList<T>> Batch<T>(this IEnumerable<T> source, int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);

        var bucket = new List<T>(size);
        foreach (var item in source)
        {
            bucket.Add(item);
            if (bucket.Count != size)
            {
                continue;
            }

            yield return bucket;
            bucket = new List<T>(size);
        }

        if (bucket.Count > 0)
        {
            yield return bucket;
        }
    }

    public static bool None<T>(this IEnumerable<T> source, Func<T, bool> predicate) => !source.Any(predicate);
}

public static class VectorMath
{
    /// <summary>Cosine similarity in [-1, 1]. Returns 0 when either vector has no magnitude.</summary>
    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
        {
            return 0d;
        }

        double dot = 0, magA = 0, magB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            magA += a[i] * (double)a[i];
            magB += b[i] * (double)b[i];
        }

        if (magA == 0 || magB == 0)
        {
            return 0d;
        }

        return dot / (Math.Sqrt(magA) * Math.Sqrt(magB));
    }
}
