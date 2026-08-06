using System.Security.Cryptography;
using System.Text;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.Security;

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    public JwtOptions Jwt { get; set; } = new();

    /// <summary>
    /// Base64 32-byte key for AES-256 encryption at rest. Supply through a
    /// secret store; a random key is generated at startup if absent, which means
    /// existing ciphertext becomes unreadable after a restart.
    /// </summary>
    public string? EncryptionKey { get; set; }

    /// <summary>PBKDF2 iteration count. Raise over time as hardware improves.</summary>
    public int PasswordIterations { get; set; } = 210_000;

    public int DefaultRateLimitPerMinute { get; set; } = 600;

    /// <summary>Grace period during which a rotated API key still works.</summary>
    public int ApiKeyRotationOverlapMinutes { get; set; } = 60;
}

public sealed class JwtOptions
{
    public string Issuer { get; set; } = "agentsystem";
    public string Audience { get; set; } = "agentsystem-api";

    /// <summary>Signing key; must be at least 32 bytes for HS256.</summary>
    public string SigningKey { get; set; } = string.Empty;

    public int AccessTokenMinutes { get; set; } = 60;
    public int RefreshTokenDays { get; set; } = 14;

    /// <summary>Tolerance for clock drift between issuer and validator.</summary>
    public int ClockSkewSeconds { get; set; } = 60;
}

/// <summary>
/// AES-256-GCM protection for secrets held at rest (API keys, webhook secrets,
/// MFA seeds). GCM is used rather than CBC so ciphertext is authenticated and
/// tampering is detected on decryption.
/// </summary>
public sealed class AesSecretProtector : ISecretProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _key;
    private readonly ILogger<AesSecretProtector> _logger;

    public AesSecretProtector(IOptions<SecurityOptions> options, ILogger<AesSecretProtector> logger)
    {
        _logger = logger;

        var configured = options.Value.EncryptionKey;

        if (string.IsNullOrWhiteSpace(configured))
        {
            _key = RandomNumberGenerator.GetBytes(32);
            _logger.LogWarning(
                "Security:EncryptionKey is not configured. A volatile key was generated - " +
                "anything encrypted now becomes unreadable after a restart. Set a persistent key before production use.");
            return;
        }

        _key = Convert.FromBase64String(configured);

        if (_key.Length != 32)
        {
            throw new InvalidOperationException("Security:EncryptionKey must decode to exactly 32 bytes for AES-256.");
        }
    }

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = Encoding.UTF8.GetBytes(plainText);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);

        // Layout: nonce || tag || ciphertext
        var payload = new byte[NonceSize + TagSize + cipher.Length];
        nonce.CopyTo(payload, 0);
        tag.CopyTo(payload, NonceSize);
        cipher.CopyTo(payload, NonceSize + TagSize);

        return Convert.ToBase64String(payload);
    }

    public string Unprotect(string cipherText)
    {
        if (string.IsNullOrEmpty(cipherText))
        {
            return string.Empty;
        }

        var payload = Convert.FromBase64String(cipherText);

        if (payload.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The ciphertext is too short to be valid.");
        }

        var nonce = payload.AsSpan(0, NonceSize);
        var tag = payload.AsSpan(NonceSize, TagSize);
        var cipher = payload.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);

        return Encoding.UTF8.GetString(plain);
    }

    public string Hash(string value)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Fixed-time comparison so hash verification cannot be timed.</summary>
    public bool VerifyHash(string value, string hash)
    {
        var computed = Encoding.UTF8.GetBytes(Hash(value));
        var expected = Encoding.UTF8.GetBytes(hash);

        return CryptographicOperations.FixedTimeEquals(computed, expected);
    }
}

/// <summary>
/// PBKDF2-HMAC-SHA512 password hashing with a per-password salt.
///
/// Stored format: <c>{iterations}.{base64 salt}.{base64 hash}</c> - self-describing,
/// so the iteration count can be raised without invalidating existing hashes.
/// </summary>
public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    private const int SaltSize = 16;
    private const int HashSize = 32;

    private readonly int _iterations;

    public Pbkdf2PasswordHasher(IOptions<SecurityOptions> options)
        => _iterations = Math.Max(100_000, options.Value.PasswordIterations);

    public string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, _iterations, HashAlgorithmName.SHA512, HashSize);

        return $"{_iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public bool Verify(string password, string hash)
    {
        var parts = hash.Split('.', 3);

        if (parts.Length != 3 || !int.TryParse(parts[0], out var iterations))
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var expected = Convert.FromBase64String(parts[2]);
            var computed = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, expected.Length);

            return CryptographicOperations.FixedTimeEquals(computed, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>True when the stored hash used fewer iterations than the current policy.</summary>
    public bool NeedsRehash(string hash)
    {
        var parts = hash.Split('.', 3);
        return parts.Length != 3 || !int.TryParse(parts[0], out var iterations) || iterations < _iterations;
    }
}

/// <summary>
/// Sliding-window rate limiter.
///
/// Unlike a fixed window, this counts events in the trailing
/// <c>window</c> from *now*, so a caller cannot send a double burst by
/// straddling a window boundary. Counters live in the distributed cache so the
/// limit is shared across instances.
/// </summary>
public sealed class SlidingWindowRateLimiter : IRateLimiter
{
    private readonly ICacheService _cache;
    private readonly IAgentMetrics _metrics;

    public SlidingWindowRateLimiter(ICacheService cache, IAgentMetrics metrics)
    {
        _cache = cache;
        _metrics = metrics;
    }

    public async Task<RateLimitResult> AcquireAsync(
        string scope,
        string key,
        int limitPerWindow,
        TimeSpan window,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = SharedKernel.Constants.CacheKeys.RateLimit(scope, key);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - window;

        var timestamps = await _cache.GetAsync<List<long>>(cacheKey, cancellationToken).ConfigureAwait(false) ?? [];

        // Drop everything that has slid out of the window.
        timestamps = [.. timestamps.Where(t => t >= cutoff.ToUnixTimeMilliseconds())];

        if (timestamps.Count >= limitPerWindow)
        {
            var oldest = DateTimeOffset.FromUnixTimeMilliseconds(timestamps.Min());
            var resetsAt = oldest.Add(window);

            _metrics.RecordRateLimitRejection(scope);

            return new RateLimitResult(false, limitPerWindow, 0, resetsAt, resetsAt - now);
        }

        timestamps.Add(now.ToUnixTimeMilliseconds());

        await _cache.SetAsync(cacheKey, timestamps, window, null, cancellationToken).ConfigureAwait(false);

        return new RateLimitResult(true, limitPerWindow, limitPerWindow - timestamps.Count, now.Add(window));
    }

    public Task ResetAsync(string scope, string key, CancellationToken cancellationToken = default)
        => _cache.RemoveAsync(SharedKernel.Constants.CacheKeys.RateLimit(scope, key), cancellationToken);
}
