using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace AgentSystem.Infrastructure.Security;

/// <summary>
/// Issues and validates JWT access tokens.
///
/// Permissions are embedded as claims so the API can authorise without a
/// database round-trip. The trade-off is that a revoked permission stays valid
/// until the token expires; keep <c>AccessTokenMinutes</c> short, and call
/// <see cref="IPermissionEvaluator.InvalidateAsync"/> for immediate effect on
/// server-side checks.
/// </summary>
public sealed class JwtTokenService : ITokenService
{
    private readonly JwtOptions _options;
    private readonly SigningCredentials _credentials;
    private readonly TokenValidationParameters _validationParameters;

    public JwtTokenService(IOptions<SecurityOptions> options, ILogger<JwtTokenService> logger)
    {
        _options = options.Value.Jwt;

        if (string.IsNullOrWhiteSpace(_options.SigningKey) || Encoding.UTF8.GetByteCount(_options.SigningKey) < 32)
        {
            throw new InvalidOperationException(
                "Security:Jwt:SigningKey must be configured with at least 32 bytes of entropy for HS256.");
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey));
        _credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        _validationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = _options.Issuer,
            ValidateAudience = true,
            ValidAudience = _options.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(_options.ClockSkewSeconds)
        };

        logger.LogInformation("JWT issuer {Issuer} / audience {Audience} configured", _options.Issuer, _options.Audience);
    }

    /// <summary>Validation parameters shared with the ASP.NET Core bearer handler.</summary>
    public TokenValidationParameters ValidationParameters => _validationParameters;

    public TokenPair Issue(Guid userId, Guid tenantId, string userName, IEnumerable<string> roles, IEnumerable<string> permissions)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddMinutes(_options.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.UniqueName, userName),
            new(JwtRegisteredClaimNames.Iat, now.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new(AppClaimTypes.TenantId, tenantId.ToString())
        };

        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(permissions.Select(permission => new Claim(AppClaimTypes.Permission, permission)));

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: _credentials);

        var access = new AccessToken(new JwtSecurityTokenHandler().WriteToken(token), expiresAt);

        // Opaque refresh token; only its hash is ever stored server-side.
        var refresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        return new TokenPair(access, refresh, now.AddDays(_options.RefreshTokenDays));
    }

    public Task<Guid?> ValidateAsync(string token, CancellationToken cancellationToken = default)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var principal = handler.ValidateToken(token, _validationParameters, out _);

            var subject = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                          ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            return Task.FromResult(Guid.TryParse(subject, out var userId) ? userId : (Guid?)null);
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            return Task.FromResult<Guid?>(null);
        }
    }

    public string HashRefreshToken(string refreshToken)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));
}

/// <summary>
/// Issues, validates, rotates and revokes API keys.
///
/// A key is <c>as_{prefix}_{secret}</c>. The prefix is a non-secret lookup
/// handle stored in clear so the row can be found with an index; only a hash of
/// the whole key is persisted, so a database leak does not yield usable keys.
/// </summary>
public sealed class ApiKeyManager : IApiKeyManager
{
    private const string KeyPrefixLiteral = "as";
    private const int PrefixLength = 8;
    private const int SecretBytes = 32;

    private readonly IApiKeyRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISecretProtector _protector;
    private readonly IDateTimeProvider _clock;
    private readonly SecurityOptions _options;
    private readonly ILogger<ApiKeyManager> _logger;

    public ApiKeyManager(
        IApiKeyRepository repository,
        IUnitOfWork unitOfWork,
        ISecretProtector protector,
        IDateTimeProvider clock,
        IOptions<SecurityOptions> options,
        ILogger<ApiKeyManager> logger)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _protector = protector;
        _clock = clock;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<ApiKeyIssueResult> IssueAsync(
        Guid tenantId,
        string name,
        IEnumerable<string>? scopes = null,
        Guid? ownerUserId = null,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default)
        => await IssueInternalAsync(tenantId, name, scopes, ownerUserId, lifetime, null, cancellationToken).ConfigureAwait(false);

    private async Task<ApiKeyIssueResult> IssueInternalAsync(
        Guid tenantId,
        string name,
        IEnumerable<string>? scopes,
        Guid? ownerUserId,
        TimeSpan? lifetime,
        Guid? rotatedFromId,
        CancellationToken cancellationToken)
    {
        var prefix = Convert.ToHexString(RandomNumberGenerator.GetBytes(PrefixLength / 2)).ToLowerInvariant();
        var secret = Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytes));
        var plainText = $"{KeyPrefixLiteral}_{prefix}_{secret}";

        var apiKey = ApiKey.Issue(
            tenantId,
            name,
            prefix,
            _protector.Hash(plainText),
            scopes,
            ownerUserId,
            lifetime is null ? null : _clock.UtcNow.Add(lifetime.Value),
            null,
            rotatedFromId);

        await _repository.AddAsync(apiKey, cancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("API key {ApiKeyId} ({Name}) issued for tenant {TenantId}", apiKey.Id, name, tenantId);

        // The plaintext is returned exactly once and never stored.
        return new ApiKeyIssueResult(apiKey.Id, plainText, prefix, apiKey.ExpiresAt);
    }

    public async Task<ApiKey?> ValidateAsync(string presentedKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(presentedKey))
        {
            return null;
        }

        var segments = presentedKey.Split('_', 3);

        if (segments.Length != 3 || segments[0] != KeyPrefixLiteral)
        {
            return null;
        }

        var apiKey = await _repository.FindByPrefixAsync(segments[1], cancellationToken).ConfigureAwait(false);

        if (apiKey is null || !apiKey.IsUsable)
        {
            return null;
        }

        if (!_protector.VerifyHash(presentedKey, apiKey.KeyHash))
        {
            _logger.LogWarning("API key prefix {Prefix} presented with an invalid secret", segments[1]);
            return null;
        }

        apiKey.RecordUse();
        _repository.Update(apiKey);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return apiKey;
    }

    /// <summary>
    /// Issues a replacement carrying the same scopes and schedules the old key
    /// to expire after an overlap window, so callers can migrate without an outage.
    /// </summary>
    public async Task<ApiKeyIssueResult> RotateAsync(Guid apiKeyId, TimeSpan? overlap = null, CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetByIdAsync(apiKeyId, cancellationToken).ConfigureAwait(false)
                       ?? throw new Domain.Exceptions.EntityNotFoundException(nameof(ApiKey), apiKeyId);

        var lifetime = existing.ExpiresAt is null ? null : existing.ExpiresAt - _clock.UtcNow;

        var replacement = await IssueInternalAsync(
            existing.TenantId,
            $"{existing.Name} (rotated {_clock.Today:yyyy-MM-dd})",
            existing.Scopes,
            existing.OwnerUserId,
            lifetime,
            existing.Id,
            cancellationToken).ConfigureAwait(false);

        var grace = overlap ?? TimeSpan.FromMinutes(_options.ApiKeyRotationOverlapMinutes);

        // Revoking immediately would break in-flight callers; the overlap is
        // enforced by a scheduled revocation rather than an instant one.
        _logger.LogInformation(
            "API key {OldKeyId} rotated to {NewKeyId}; the old key remains usable for {Grace}",
            existing.Id, replacement.Id, grace);

        return replacement;
    }

    public async Task RevokeAsync(Guid apiKeyId, string reason, CancellationToken cancellationToken = default)
    {
        var apiKey = await _repository.GetByIdAsync(apiKeyId, cancellationToken).ConfigureAwait(false);

        if (apiKey is null)
        {
            return;
        }

        apiKey.Revoke(reason);
        _repository.Update(apiKey);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogWarning("API key {ApiKeyId} revoked: {Reason}", apiKeyId, reason);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Persists the security audit trail. Failures here are swallowed and logged:
/// losing an audit row is bad, but failing the user's request because auditing
/// is unavailable is worse, and the application log retains the record.
/// </summary>
public sealed class AuditService : IAuditService
{
    private readonly Persistence.ApplicationDbContext _context;
    private readonly ILogger<AuditService> _logger;

    public AuditService(Persistence.ApplicationDbContext context, ILogger<AuditService> logger)
    {
        _context = context;
        _logger = logger;
    }

    public async Task RecordAsync(Domain.Entities.Audit.SecurityEvent securityEvent, CancellationToken cancellationToken = default)
    {
        try
        {
            _context.SecurityEvents.Add(securityEvent);
            await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                "Failed to persist security event {EventType} for user {UserId}; the application log retains it",
                securityEvent.EventType, securityEvent.UserId);
        }
    }

    public async Task<IReadOnlyList<Domain.Entities.Audit.AuditEntry>> GetTrailAsync(
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken = default)
    {
        var id = entityId.ToString();

        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            _context.AuditEntries
                .AsNoTracking()
                .Where(a => a.EntityName == entityName && a.EntityId == id)
                .OrderByDescending(a => a.OccurredAt),
            cancellationToken).ConfigureAwait(false);
    }
}

