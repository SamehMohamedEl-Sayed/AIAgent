using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Infrastructure.AIProviders;
using AgentSystem.Infrastructure.BackgroundServices;
using AgentSystem.Infrastructure.Data;
using AgentSystem.Infrastructure.Memory;
using AgentSystem.Infrastructure.Observability;
using AgentSystem.Infrastructure.Offline;
using AgentSystem.Infrastructure.Persistence;
using AgentSystem.Infrastructure.Persistence.Interceptors;
using AgentSystem.Infrastructure.Persistence.Repositories;
using AgentSystem.Infrastructure.Security;
using AgentSystem.Infrastructure.Services.Cache;
using AgentSystem.Infrastructure.Services.ExternalApis;
using AgentSystem.Infrastructure.Services.FileProcessing;
using AgentSystem.Infrastructure.Services.MessageBus;
using AgentSystem.Infrastructure.Webhooks;
using AgentSystem.SharedKernel;
using AgentSystem.SharedKernel.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Polly;

namespace AgentSystem.Infrastructure;

public sealed class InfrastructureOptions
{
    public const string SectionName = "Infrastructure";

    /// <summary><c>SqlServer</c>, <c>Sqlite</c> or <c>InMemory</c>.</summary>
    public string DatabaseProvider { get; set; } = "SqlServer";

    /// <summary>Root directory for the local blob store.</summary>
    public string FileStorageRoot { get; set; } = "storage";

    /// <summary>Redis connection string. When empty the cache is process-local only.</summary>
    public string? RedisConnectionString { get; set; }

    public bool EnableBackgroundWorkers { get; set; } = true;

    public bool EnableTelemetry { get; set; } = true;
}

public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// Registers persistence, AI providers, caching, messaging, security and the
    /// background workers.
    ///
    /// Every dependency is bound to an interface declared in the Application
    /// layer, so a substitute (a fake provider, an S3 file store, a Kafka bus)
    /// is a one-line replacement here.
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSharedKernel();

        var options = configuration.GetSection(InfrastructureOptions.SectionName).Get<InfrastructureOptions>()
                      ?? new InfrastructureOptions();

        services.Configure<InfrastructureOptions>(configuration.GetSection(InfrastructureOptions.SectionName));
        services.Configure<AiOptions>(configuration.GetSection(AiOptions.SectionName));
        services.Configure<SecurityOptions>(configuration.GetSection(SecurityOptions.SectionName));
        services.Configure<Security.AuthorizationOptions>(configuration.GetSection(Security.AuthorizationOptions.SectionName));

        services.AddPersistence(configuration, options);
        services.AddObservability(options);
        services.AddCaching(options);
        services.AddSecurity();
        services.AddAiProviders(configuration);
        services.AddDataProviders(configuration);
        services.AddMessaging(configuration);
        services.AddFileServices(options);

        services.TryAddScoped<IMemoryStore, AgentMemoryStore>();
        services.TryAddScoped<IWebhookDispatcher, WebhookDispatcher>();

        if (options.EnableBackgroundWorkers)
        {
            services.AddHostedService<ConnectivityMonitor>();
            services.AddHostedService<OfflineQueueProcessor>();
            services.AddHostedService<WebhookDeliveryWorker>();
            services.AddHostedService<OutboxRelay>();
            services.AddHostedService<MaintenanceWorker>();
        }

        return services;
    }

    private static IServiceCollection AddPersistence(
        this IServiceCollection services,
        IConfiguration configuration,
        InfrastructureOptions options)
    {
        services.AddScoped<AuditInterceptor>();
        services.AddScoped<OutboxInterceptor>();

        var connectionString = configuration.GetConnectionString("Default") ?? "Data Source=agentsystem.db";

        services.AddDbContext<ApplicationDbContext>((provider, builder) =>
        {
            switch (options.DatabaseProvider.ToLowerInvariant())
            {
                case "sqlite":
                    builder.UseSqlite(connectionString);
                    break;

                case "inmemory":
                    // Used by tests and by the "no database required" dev profile.
                    builder.UseInMemoryDatabase("agentsystem");
                    break;

                default:
                    builder.UseSqlServer(connectionString, sql =>
                    {
                        // Transient faults are retried by the provider rather than surfacing to callers.
                        sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null);
                        sql.CommandTimeout(60);
                    });
                    break;
            }

            builder.AddInterceptors(
                provider.GetRequiredService<AuditInterceptor>(),
                provider.GetRequiredService<OutboxInterceptor>());
        });

        // The offline queue lives in its own SQLite file so it survives the main
        // database being unreachable - the exact condition it exists for.
        var queueConnection = configuration[$"{AiOptions.SectionName}:Offline:QueueConnectionString"]
                              ?? "Data Source=offline-queue.db";

        services.AddDbContextFactory<OfflineQueueDbContext>(builder => builder.UseSqlite(queueConnection));

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped(typeof(IRepository<>), typeof(Repository<>));
        services.AddScoped<IAgentRepository, AgentRepository>();
        services.AddScoped<IConversationRepository, ConversationRepository>();
        services.AddScoped<IDocumentRepository, DocumentRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IRoleRepository, RoleRepository>();
        services.AddScoped<IApiKeyRepository, ApiKeyRepository>();
        services.AddScoped<ITenantRepository, TenantRepository>();
        services.AddScoped<IWakalaContractRepository, WakalaContractRepository>();
        services.AddScoped<ISupportTicketRepository, SupportTicketRepository>();
        services.AddScoped<IWebhookSubscriptionRepository, WebhookSubscriptionRepository>();

        services.AddScoped<DatabaseSeeder>();

        return services;
    }

    private static IServiceCollection AddObservability(this IServiceCollection services, InfrastructureOptions options)
    {
        if (options.EnableTelemetry)
        {
            services.TryAddSingleton<IAgentMetrics, AgentMetrics>();
        }
        else
        {
            services.TryAddSingleton<IAgentMetrics, NullAgentMetrics>();
        }

        return services;
    }

    private static IServiceCollection AddCaching(this IServiceCollection services, InfrastructureOptions options)
    {
        services.AddMemoryCache(cache => cache.SizeLimit = 10_000);

        if (!string.IsNullOrWhiteSpace(options.RedisConnectionString))
        {
            services.AddStackExchangeRedisCache(redis =>
            {
                redis.Configuration = options.RedisConnectionString;
                redis.InstanceName = "agentsystem:";
            });
        }

        services.TryAddSingleton<ICacheService, MultiLevelCacheService>();
        return services;
    }

    private static IServiceCollection AddSecurity(this IServiceCollection services)
    {
        services.TryAddSingleton<ISecretProtector, AesSecretProtector>();
        services.TryAddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.TryAddSingleton<ITokenService, JwtTokenService>();
        services.TryAddSingleton<IRateLimiter, SlidingWindowRateLimiter>();
        services.TryAddScoped<IPermissionEvaluator, PermissionEvaluator>();
        services.TryAddScoped<IApiKeyManager, ApiKeyManager>();
        services.TryAddScoped<IAuditService, AuditService>();
        return services;
    }

    private static IServiceCollection AddAiProviders(this IServiceCollection services, IConfiguration configuration)
    {
        var aiOptions = configuration.GetSection(AiOptions.SectionName).Get<AiOptions>() ?? new AiOptions();

        // One named client per provider so timeouts, handlers and connection
        // pools do not interfere with each other.
        foreach (var (key, provider) in aiOptions.Providers.Where(p => p.Value.Enabled))
        {
            services.AddHttpClient($"ai:{key}", client =>
                {
                    client.Timeout = TimeSpan.FromSeconds(provider.TimeoutSeconds);
                })
                .AddPolicyHandler(HttpPolicies.Build(provider));
        }

        services.AddHttpClient("webhooks", client => client.Timeout = TimeSpan.FromSeconds(20));

        services.TryAddSingleton<IAIProviderFactory, AiProviderFactory>();
        services.TryAddSingleton<IOfflineStateManager, OfflineStateManager>();
        services.TryAddSingleton<IOfflineQueue, OfflineQueue>();

        return services;
    }

    private static IServiceCollection AddDataProviders(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IDataProvider, SqlDataProvider>();
        services.AddScoped<IDataProviderFactory, DataProviderFactory>();

        var vectorOptions = configuration.GetSection(VectorStoreOptions.SectionName).Get<VectorStoreOptions>()
                            ?? new VectorStoreOptions();

        services.AddSingleton(vectorOptions);

        if (vectorOptions.Provider.Equals("PgVector", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(vectorOptions.ConnectionString))
        {
            services.TryAddSingleton<IVectorStore, PgVectorStore>();
        }
        else
        {
            services.TryAddSingleton<IVectorStore, InMemoryVectorStore>();
        }

        var restOptions = configuration.GetSection(RestApiOptions.SectionName).Get<RestApiOptions>();

        if (restOptions is not null && !string.IsNullOrWhiteSpace(restOptions.BaseUrl))
        {
            services.AddSingleton(restOptions);

            services.AddHttpClient<RestApiDataProvider>(client => client.Timeout = TimeSpan.FromSeconds(restOptions.TimeoutSeconds))
                .AddPolicyHandler(HttpPolicies.BuildDefault());

            services.AddScoped<IDataProvider>(provider => provider.GetRequiredService<RestApiDataProvider>());
        }

        return services;
    }

    private static IServiceCollection AddMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        var busOptions = configuration.GetSection(MessageBusOptions.SectionName).Get<MessageBusOptions>()
                         ?? new MessageBusOptions();

        services.AddSingleton(busOptions);

        if (busOptions.Provider.Equals("RabbitMQ", StringComparison.OrdinalIgnoreCase))
        {
            services.TryAddSingleton<IMessageBus, RabbitMqMessageBus>();
        }
        else
        {
            services.TryAddSingleton<IMessageBus, InMemoryMessageBus>();
        }

        return services;
    }

    private static IServiceCollection AddFileServices(this IServiceCollection services, InfrastructureOptions options)
    {
        services.TryAddSingleton<IExcelService, ExcelService>();
        services.TryAddSingleton<ICsvService, CsvService>();

        services.TryAddSingleton<IFileStorage>(provider => new LocalFileStorage(
            Path.IsPathRooted(options.FileStorageRoot)
                ? options.FileStorageRoot
                : Path.Combine(AppContext.BaseDirectory, options.FileStorageRoot),
            provider.GetRequiredService<ILogger<LocalFileStorage>>()));

        // Data-provider adapters over the file services, so an agent can address
        // a spreadsheet the same way it addresses a table.
        services.AddScoped<IDataProvider, ExcelDataProvider>();
        services.AddScoped<IDataProvider, CsvDataProvider>();

        return services;
    }
}

/// <summary>
/// Outbound HTTP resilience. Retries are jittered so a fleet of instances does
/// not synchronise their retries into a thundering herd.
/// </summary>
internal static class HttpPolicies
{
    public static IAsyncPolicy<HttpResponseMessage> Build(ProviderOptions provider)
        => Policy.WrapAsync(
            Polly.Extensions.Http.HttpPolicyExtensions
                .HandleTransientHttpError()
                .OrResult(r => r.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                .WaitAndRetryAsync(
                    provider.MaxRetries,
                    attempt => TimeSpan.FromMilliseconds(Math.Pow(2, attempt) * 200 + Random.Shared.Next(0, 250))),
            Polly.Extensions.Http.HttpPolicyExtensions
                .HandleTransientHttpError()
                .CircuitBreakerAsync(
                    provider.CircuitBreakerThreshold,
                    TimeSpan.FromSeconds(provider.CircuitBreakerDurationSeconds)));

    public static IAsyncPolicy<HttpResponseMessage> BuildDefault()
        => Build(new ProviderOptions { MaxRetries = 3, CircuitBreakerThreshold = 5, CircuitBreakerDurationSeconds = 30 });
}
