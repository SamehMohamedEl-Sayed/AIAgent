using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Specifications;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Services.ExternalApis;

public sealed class RestApiOptions
{
    public const string SectionName = "RestApi";

    public string BaseUrl { get; set; } = string.Empty;

    /// <summary><c>None</c>, <c>ApiKey</c>, <c>Bearer</c> or <c>OAuth2</c>.</summary>
    public string AuthMode { get; set; } = "None";

    public string? ApiKey { get; set; }

    public string ApiKeyHeader { get; set; } = "X-Api-Key";

    public string? BearerToken { get; set; }

    // OAuth2 client-credentials settings.
    public string? TokenEndpoint { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Scope { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    public int CacheSeconds { get; set; } = 60;

    /// <summary>Page-size parameter used when walking a paginated collection.</summary>
    public int PageSize { get; set; } = 100;

    public Dictionary<string, string> Headers { get; set; } = [];
}

/// <summary>
/// Reads and writes a remote REST resource behind the same
/// <see cref="IDataProvider"/> contract as the database.
///
/// It handles OAuth2 client-credentials token acquisition (with refresh before
/// expiry), response caching, and automatic pagination when reading collections.
/// Retry and circuit-breaking come from the Polly handler attached to the named
/// <see cref="HttpClient"/> in dependency registration.
/// </summary>
public sealed class RestApiDataProvider : IDataProvider
{
    private readonly HttpClient _http;
    private readonly RestApiOptions _options;
    private readonly ICacheService _cache;
    private readonly ILogger<RestApiDataProvider> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public RestApiDataProvider(HttpClient http, RestApiOptions options, ICacheService cache, ILogger<RestApiDataProvider> logger)
    {
        _http = http;
        _options = options;
        _cache = cache;
        _logger = logger;

        if (!string.IsNullOrWhiteSpace(_options.BaseUrl) && _http.BaseAddress is null)
        {
            _http.BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
        }

        _http.Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);

        foreach (var header in _options.Headers.Where(h => !_http.DefaultRequestHeaders.Contains(h.Key)))
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    public string Kind => "rest";

    public bool IsReadOnly => false;

    public async Task<T?> GetByIdAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
    {
        var resource = ResourceNameOf<T>();
        var cacheKey = $"rest:{resource}:{id}";

        return await _cache.GetOrCreateAsync(
            cacheKey,
            async token =>
            {
                await AuthenticateAsync(token).ConfigureAwait(false);

                using var response = await _http.GetAsync($"{resource}/{id}", token).ConfigureAwait(false);

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return null;
                }

                response.EnsureSuccessStatusCode();

                return await response.Content.ReadFromJsonAsync<T>(JsonDefaults.Options, token).ConfigureAwait(false);
            },
            TimeSpan.FromSeconds(_options.CacheSeconds),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Walks every page of a collection endpoint. Stops when a page comes back
    /// short, which is the convention both offset and page-number APIs share.
    /// </summary>
    public async Task<IEnumerable<T>> GetAllAsync<T>(CancellationToken cancellationToken = default) where T : class
    {
        await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

        var resource = ResourceNameOf<T>();
        var results = new List<T>();
        var page = 1;

        while (!cancellationToken.IsCancellationRequested)
        {
            using var response = await _http
                .GetAsync($"{resource}?page={page}&pageSize={_options.PageSize}", cancellationToken)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var batch = ExtractCollection<T>(payload);

            if (batch.Count == 0)
            {
                break;
            }

            results.AddRange(batch);

            if (batch.Count < _options.PageSize)
            {
                break;
            }

            page++;

            // Defensive ceiling so a misbehaving API cannot spin forever.
            if (page > 1000)
            {
                _logger.LogWarning("Pagination for {Resource} stopped at the 1000-page ceiling", resource);
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// Fetches the collection and applies the specification's predicate locally.
    /// A remote API cannot evaluate an arbitrary expression tree, so filtering
    /// happens after transfer - prefer <see cref="QueryAsync{T}"/> with a
    /// server-side query string for large collections.
    /// </summary>
    public async Task<IEnumerable<T>> FindAsync<T>(ISpecification<T> specification, CancellationToken cancellationToken = default) where T : class
    {
        var all = await GetAllAsync<T>(cancellationToken).ConfigureAwait(false);
        var filtered = specification.Criteria is null ? all : all.Where(specification.Criteria.Compile());

        if (specification.Skip is { } skip)
        {
            filtered = filtered.Skip(skip);
        }

        if (specification.Take is { } take)
        {
            filtered = filtered.Take(take);
        }

        return filtered.ToArray();
    }

    public async Task<T> AddAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
    {
        await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

        using var response = await _http
            .PostAsync(ResourceNameOf<T>(), JsonContent(entity), cancellationToken)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var created = await response.Content.ReadFromJsonAsync<T>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false);
        return created ?? entity;
    }

    public async Task<T> UpdateAsync<T>(T entity, CancellationToken cancellationToken = default) where T : class
    {
        await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

        var resource = ResourceNameOf<T>();
        var id = IdOf(entity);

        using var response = await _http
            .PutAsync(id is null ? resource : $"{resource}/{id}", JsonContent(entity), cancellationToken)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        // The cached copy is now stale.
        if (id is not null)
        {
            await _cache.RemoveAsync($"rest:{resource}:{id}", cancellationToken).ConfigureAwait(false);
        }

        var updated = await response.Content.ReadFromJsonAsync<T>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false);
        return updated ?? entity;
    }

    public async Task DeleteAsync<T>(object id, CancellationToken cancellationToken = default) where T : class
    {
        await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

        var resource = ResourceNameOf<T>();

        using var response = await _http.DeleteAsync($"{resource}/{id}", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await _cache.RemoveAsync($"rest:{resource}:{id}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>REST writes are immediate; there is nothing to flush.</summary>
    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

    /// <summary>
    /// Issues a GET against a relative path. <paramref name="parameters"/> is
    /// appended as an escaped query string, so callers never build URLs by
    /// concatenation.
    /// </summary>
    public async Task<IEnumerable<T>> QueryAsync<T>(string query, object? parameters = null, CancellationToken cancellationToken = default)
    {
        await AuthenticateAsync(cancellationToken).ConfigureAwait(false);

        var path = query.TrimStart('/');

        if (parameters is not null)
        {
            var values = parameters as IDictionary<string, object?>
                         ?? parameters.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(parameters));

            var queryString = string.Join('&', values
                .Where(v => v.Value is not null)
                .Select(v => $"{Uri.EscapeDataString(v.Key)}={Uri.EscapeDataString(v.Value!.ToString()!)}"));

            if (queryString.Length > 0)
            {
                path += (path.Contains('?') ? "&" : "?") + queryString;
            }
        }

        using var response = await _http.GetAsync(path, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ExtractCollection<T>(payload);
    }

    /// <summary>
    /// Handles both a bare JSON array and the common envelope shapes
    /// (<c>data</c>, <c>items</c>, <c>results</c>, <c>value</c>).
    /// </summary>
    internal static IReadOnlyList<T> ExtractCollection<T>(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return [];
        }

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.Deserialize<List<T>>(JsonDefaults.Options) ?? [];
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in (string[])["data", "items", "results", "value", "records"])
            {
                if (root.TryGetProperty(name, out var collection) && collection.ValueKind == JsonValueKind.Array)
                {
                    return collection.Deserialize<List<T>>(JsonDefaults.Options) ?? [];
                }
            }

            // A single object is a collection of one.
            var single = root.Deserialize<T>(JsonDefaults.Options);
            return single is null ? [] : [single];
        }

        return [];
    }

    /// <summary>
    /// Applies the configured credential. For OAuth2 a client-credentials token
    /// is fetched and refreshed a minute before expiry so a request never
    /// travels with an about-to-expire token.
    /// </summary>
    private async Task AuthenticateAsync(CancellationToken cancellationToken)
    {
        switch (_options.AuthMode.ToLowerInvariant())
        {
            case "apikey" when !string.IsNullOrWhiteSpace(_options.ApiKey):
                if (!_http.DefaultRequestHeaders.Contains(_options.ApiKeyHeader))
                {
                    _http.DefaultRequestHeaders.TryAddWithoutValidation(_options.ApiKeyHeader, _options.ApiKey);
                }

                break;

            case "bearer" when !string.IsNullOrWhiteSpace(_options.BearerToken):
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.BearerToken);
                break;

            case "oauth2":
                var token = await GetOAuthTokenAsync(cancellationToken).ConfigureAwait(false);
                if (token is not null)
                {
                    _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                break;
        }
    }

    private async Task<string?> GetOAuthTokenAsync(CancellationToken cancellationToken)
    {
        if (_accessToken is not null && _tokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return _accessToken;
        }

        if (string.IsNullOrWhiteSpace(_options.TokenEndpoint))
        {
            return null;
        }

        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_accessToken is not null && _tokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return _accessToken;
            }

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId ?? string.Empty,
                ["client_secret"] = _options.ClientSecret ?? string.Empty
            };

            if (!string.IsNullOrWhiteSpace(_options.Scope))
            {
                form["scope"] = _options.Scope;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form)
            };

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var body = await response.Content.ReadFromJsonAsync<OAuthTokenResponse>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false);

            _accessToken = body?.AccessToken;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(body?.ExpiresIn ?? 3600);

            _logger.LogDebug("OAuth2 token acquired, expiring at {ExpiresAt:u}", _tokenExpiresAt);
            return _accessToken;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OAuth2 client-credentials exchange failed");
            return null;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static HttpContent JsonContent<T>(T value)
        => new StringContent(JsonSerializer.Serialize(value, JsonDefaults.Options), System.Text.Encoding.UTF8, "application/json");

    /// <summary>Naive pluralisation: <c>Contract</c> becomes <c>contracts</c>.</summary>
    private static string ResourceNameOf<T>()
    {
        var name = typeof(T).Name.ToLowerInvariant();
        return name.EndsWith('s') ? name : name + "s";
    }

    private static object? IdOf<T>(T entity)
        => typeof(T).GetProperty("Id")?.GetValue(entity);

    private sealed record OAuthTokenResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("expires_in")]
        public int ExpiresIn { get; init; }
    }
}

