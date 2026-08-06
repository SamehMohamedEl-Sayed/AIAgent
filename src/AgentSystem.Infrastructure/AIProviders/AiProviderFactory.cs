using System.Collections.Concurrent;
using System.Diagnostics;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Infrastructure.AIProviders.Claude;
using AgentSystem.Infrastructure.AIProviders.Custom;
using AgentSystem.Infrastructure.AIProviders.Ollama;
using AgentSystem.Infrastructure.AIProviders.OpenAI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.AIProviders;

/// <summary>
/// Builds and caches one adapter per configured provider key, and decides the
/// order in which they are tried when the preferred one is down.
/// </summary>
public sealed class AiProviderFactory : IAIProviderFactory
{
    private readonly AiOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IServiceProvider _services;
    private readonly ILogger<AiProviderFactory> _logger;

    /// <summary>Bare adapters, with no resilience behaviour attached.</summary>
    private readonly ConcurrentDictionary<string, IAIService> _raw = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Adapters wrapped in <see cref="Decorators.ResilientAiService"/>, handed to callers.</summary>
    private readonly ConcurrentDictionary<string, IAIService> _decorated = new(StringComparer.OrdinalIgnoreCase);

    public AiProviderFactory(
        IOptions<AiOptions> options,
        IHttpClientFactory httpClientFactory,
        IServiceProvider services,
        ILogger<AiProviderFactory> logger)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _services = services;
        _logger = logger;
    }

    public IReadOnlyCollection<string> RegisteredKeys
        => [.. _options.Providers.Where(p => p.Value.Enabled).Select(p => p.Key)];

    public bool IsRegistered(string providerKey)
        => _options.Providers.TryGetValue(providerKey, out var provider) && provider.Enabled;

    public IAIService Get(string? providerKey = null)
    {
        var key = providerKey;

        if (string.IsNullOrWhiteSpace(key) || !IsRegistered(key))
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                _logger.LogWarning("Provider '{ProviderKey}' is not registered; falling back to the default", key);
            }

            key = _options.DefaultProvider;
        }

        if (!IsRegistered(key))
        {
            throw new InvalidOperationException(
                $"No enabled AI provider is configured. Set AI:DefaultProvider to one of: {string.Join(", ", RegisteredKeys)}.");
        }

        return _decorated.GetOrAdd(key, Decorate);
    }

    /// <summary>
    /// The bare adapter for a key, without resilience behaviour. Used by
    /// <see cref="Decorators.ResilientAiService"/> so that walking the failover
    /// chain does not re-enter the failover logic.
    /// </summary>
    public IAIService GetRaw(string providerKey) => _raw.GetOrAdd(providerKey, Build);

    /// <summary>
    /// Preferred provider first, then the explicit failover order, then anything
    /// else that is enabled. Local providers sort last so they act as the
    /// offline safety net rather than the first choice.
    ///
    /// Returns raw adapters by design - the caller is the resilience decorator.
    /// </summary>
    public IReadOnlyList<IAIService> GetFailoverChain(string? preferredKey = null)
    {
        var ordered = new List<string>();

        var preferred = string.IsNullOrWhiteSpace(preferredKey) ? _options.DefaultProvider : preferredKey;
        if (IsRegistered(preferred))
        {
            ordered.Add(preferred);
        }

        ordered.AddRange(_options.FailoverOrder.Where(k => IsRegistered(k) && !ordered.Contains(k, StringComparer.OrdinalIgnoreCase)));

        var remaining = RegisteredKeys
            .Where(k => !ordered.Contains(k, StringComparer.OrdinalIgnoreCase))
            .OrderBy(k => _options.Providers[k].IsLocal ? 1 : 0)
            .ThenBy(k => k, StringComparer.Ordinal);

        ordered.AddRange(remaining);

        return [.. ordered.Select(GetRaw)];
    }

    /// <summary>
    /// Wraps a raw adapter with caching, failover and offline queueing. Built
    /// lazily and cached so the decorator's own state is shared across calls.
    /// </summary>
    private IAIService Decorate(string key)
        => new Decorators.ResilientAiService(
            GetRaw(key),
            this,
            _services.GetRequiredService<IOfflineStateManager>(),
            _services.GetRequiredService<IOfflineQueue>(),
            _services.GetRequiredService<ICacheService>(),
            _services.GetRequiredService<IAgentMetrics>(),
            _services.GetRequiredService<IOptions<AiOptions>>(),
            _services.GetRequiredService<ILogger<Decorators.ResilientAiService>>());

    public async Task<IReadOnlyList<ProviderHealth>> CheckAllAsync(CancellationToken cancellationToken = default)
    {
        var checks = RegisteredKeys.Select(async key =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                // Probe the bare adapter so a health check never triggers failover.
                var available = await GetRaw(key).IsAvailableAsync(cancellationToken).ConfigureAwait(false);
                stopwatch.Stop();
                return new ProviderHealth(key, available, stopwatch.ElapsedMilliseconds, DateTimeOffset.UtcNow,
                    available ? null : "The health probe did not succeed.");
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                return new ProviderHealth(key, false, stopwatch.ElapsedMilliseconds, DateTimeOffset.UtcNow, ex.Message);
            }
        });

        return await Task.WhenAll(checks).ConfigureAwait(false);
    }

    /// <summary>
    /// Constructs the adapter for a key. Each provider gets its own named
    /// <see cref="HttpClient"/> so timeouts, handlers and connection pools stay isolated.
    /// </summary>
    private IAIService Build(string key)
    {
        var options = _options.Providers[key];
        var httpClient = _httpClientFactory.CreateClient($"ai:{key}");

        var kind = Enum.TryParse<Domain.Enums.AiProviderKind>(options.Kind, ignoreCase: true, out var parsed)
            ? parsed
            : Domain.Enums.AiProviderKind.Custom;

        IAIService provider = kind switch
        {
            Domain.Enums.AiProviderKind.Ollama =>
                new OllamaProvider(key, options, httpClient, _services.GetRequiredService<ILogger<OllamaProvider>>()),

            Domain.Enums.AiProviderKind.OpenAI =>
                new OpenAIProvider(key, options, httpClient, _services.GetRequiredService<ILogger<OpenAIProvider>>()),

            Domain.Enums.AiProviderKind.Claude =>
                new ClaudeProvider(key, options, httpClient, _services.GetRequiredService<ILogger<ClaudeProvider>>()),

            _ => new CustomHttpProvider(
                key, options, httpClient,
                _services.GetRequiredService<ILogger<CustomHttpProvider>>(),
                _services.GetRequiredService<ILogger<OpenAIProvider>>())
        };

        _logger.LogInformation(
            "AI provider '{ProviderKey}' initialised ({Kind}, model {Model}, local {IsLocal})",
            key, kind, options.DefaultModel, options.IsLocal);

        return provider;
    }
}
