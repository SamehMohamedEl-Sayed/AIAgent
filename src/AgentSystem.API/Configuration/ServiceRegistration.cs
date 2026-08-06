using System.Text.Json;
using AgentSystem.API.Authentication;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Infrastructure.Security;
using AgentSystem.SharedKernel.Constants;
using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace AgentSystem.API.Configuration;

public static class ApiServiceRegistration
{
    /// <summary>
    /// Registers both authentication schemes. JWT is the default; a request
    /// carrying <c>X-Api-Key</c> is handled by the API-key scheme instead, so
    /// interactive and machine callers share every endpoint.
    /// </summary>
    public static IServiceCollection AddApiSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        var security = configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();

        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = !configuration.GetValue("Security:Jwt:AllowHttp", false);
                options.SaveToken = true;

                options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = security.Jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = security.Jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
                        System.Text.Encoding.UTF8.GetBytes(security.Jwt.SigningKey)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(security.Jwt.ClockSkewSeconds),
                    NameClaimType = System.Security.Claims.ClaimTypes.NameIdentifier,
                    RoleClaimType = System.Security.Claims.ClaimTypes.Role
                };

                options.Events = new JwtBearerEvents
                {
                    // SignalR cannot set an Authorization header on the WebSocket
                    // handshake, so the token arrives as a query parameter.
                    OnMessageReceived = context =>
                    {
                        var token = context.Request.Query["access_token"].FirstOrDefault();

                        if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                        {
                            context.Token = token;
                        }

                        return Task.CompletedTask;
                    }
                };
            })
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationOptions.Scheme, _ => { });

        services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
        services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();

        services.AddAuthorization(options =>
        {
            // Either scheme satisfies the default policy.
            options.DefaultPolicy = new AuthorizationPolicyBuilder(
                    JwtBearerDefaults.AuthenticationScheme,
                    ApiKeyAuthenticationOptions.Scheme)
                .RequireAuthenticatedUser()
                .Build();

            options.AddPolicy(Policies.RequireAuthenticated, policy => policy.RequireAuthenticatedUser());
            options.AddPolicy(Policies.RequireAdmin, policy => policy.RequireRole(Roles.Admin));
            options.AddPolicy(Policies.RequireManager, policy => policy.RequireRole(Roles.Admin, Roles.Manager));

            options.AddPolicy(Policies.CanExecuteAgents, policy =>
                policy.AddRequirements(new PermissionRequirement(Permissions.ExecuteAgent)));

            options.AddPolicy(Policies.CanConfigureSystem, policy =>
                policy.AddRequirements(new PermissionRequirement(Permissions.ConfigureSystem)));
        });

        return services;
    }

    /// <summary>URL-segment API versioning plus a Swagger document per version.</summary>
    public static IServiceCollection AddApiVersioningAndDocs(this IServiceCollection services)
    {
        services.AddApiVersioning(options =>
            {
                options.DefaultApiVersion = new ApiVersion(1, 0);
                options.AssumeDefaultVersionWhenUnspecified = true;
                options.ReportApiVersions = true;
                options.ApiVersionReader = ApiVersionReader.Combine(
                    new UrlSegmentApiVersionReader(),
                    new HeaderApiVersionReader("X-Api-Version"));
            })
            .AddApiExplorer(options =>
            {
                options.GroupNameFormat = "'v'VVV";
                options.SubstituteApiVersionInUrl = true;
            });

        services.AddEndpointsApiExplorer();
        services.AddTransient<IConfigureOptions<SwaggerGenOptions>, ConfigureSwaggerOptions>();

        services.AddSwaggerGen(options =>
        {
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "JWT access token obtained from POST /api/v1/auth/login."
            });

            options.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
            {
                Name = HttpHeaders.ApiKey,
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Description = "Machine credential issued from POST /api/v1/admin/api-keys."
            });

            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
                [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "ApiKey" } }] = []
            });

            var xmlFile = Path.Combine(AppContext.BaseDirectory, $"{System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name}.xml");

            if (File.Exists(xmlFile))
            {
                options.IncludeXmlComments(xmlFile);
            }

            options.CustomSchemaIds(type => type.FullName?.Replace('+', '.'));
        });

        return services;
    }

    /// <summary>
    /// Health checks. Only dependencies tagged <c>ready</c> gate readiness;
    /// liveness deliberately checks nothing so a dependency outage does not
    /// cause the orchestrator to restart a healthy process.
    /// </summary>
    public static IServiceCollection AddApiHealthChecks(this IServiceCollection services, IConfiguration configuration)
    {
        var builder = services.AddHealthChecks()
            .AddDbContextCheck<Infrastructure.Persistence.ApplicationDbContext>(
                "database", tags: ["ready", "db"])
            .AddCheck<AiProviderHealthCheck>("ai-providers", tags: ["ready", "ai"])
            .AddCheck<OfflineQueueHealthCheck>("offline-queue", tags: ["queue"])
            .AddCheck<DiskSpaceHealthCheck>("disk-space", tags: ["infra"]);

        var redis = configuration["Infrastructure:RedisConnectionString"];

        if (!string.IsNullOrWhiteSpace(redis))
        {
            builder.AddRedis(redis, name: "redis", tags: ["ready", "cache"]);
        }

        return services;
    }

    /// <summary>
    /// OpenTelemetry traces and metrics, exported over OTLP so any compatible
    /// backend (Jaeger, Tempo, Application Insights, Prometheus via collector)
    /// can consume them without a code change.
    /// </summary>
    public static IServiceCollection AddApiTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue("Infrastructure:EnableTelemetry", true))
        {
            return services;
        }

        var otlpEndpoint = configuration["Telemetry:OtlpEndpoint"];

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(Telemetry.ServiceName, serviceVersion: "1.0.0")
                .AddAttributes(new Dictionary<string, object>
                {
                    ["deployment.environment"] = configuration["ASPNETCORE_ENVIRONMENT"] ?? "Production"
                }))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(Telemetry.ActivitySourceName)
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        // Health probes would otherwise dominate the trace volume.
                        options.Filter = context => !context.Request.Path.StartsWithSegments("/health");
                    })
                    .AddHttpClientInstrumentation();

                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                {
                    tracing.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(otlpEndpoint));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(Telemetry.MeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();

                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                {
                    metrics.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(otlpEndpoint));
                }
            });

        return services;
    }
}

/// <summary>Generates one Swagger document per discovered API version.</summary>
public sealed class ConfigureSwaggerOptions : IConfigureOptions<SwaggerGenOptions>
{
    private readonly IApiVersionDescriptionProvider _provider;

    public ConfigureSwaggerOptions(IApiVersionDescriptionProvider provider) => _provider = provider;

    public void Configure(SwaggerGenOptions options)
    {
        foreach (var description in _provider.ApiVersionDescriptions)
        {
            options.SwaggerDoc(description.GroupName, new OpenApiInfo
            {
                Title = "AgentSystem API",
                Version = description.ApiVersion.ToString(),
                Description = description.IsDeprecated
                    ? "This API version is deprecated and will be withdrawn. Migrate to the current version."
                    : "Enterprise AI agent platform: agent definition, execution, conversations, knowledge retrieval and administration.",
                Contact = new OpenApiContact { Name = "AgentSystem" }
            });
        }
    }
}

/// <summary>Uniform JSON body for every health endpoint.</summary>
public static class HealthCheckResponseWriter
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";

        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                durationMs = entry.Value.Duration.TotalMilliseconds,
                description = entry.Value.Description,
                // Exception detail is deliberately omitted: health endpoints are
                // usually unauthenticated.
                error = entry.Value.Exception is null ? null : "See the application log."
            })
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, SharedKernel.Extensions.JsonDefaults.Options));
    }
}

/// <summary>Degraded when only local providers answer; unhealthy when none do.</summary>
public sealed class AiProviderHealthCheck : IHealthCheck
{
    private readonly IAIProviderFactory _providers;

    public AiProviderHealthCheck(IAIProviderFactory providers) => _providers = providers;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var health = await _providers.CheckAllAsync(cancellationToken).ConfigureAwait(false);

        if (health.Count == 0)
        {
            return HealthCheckResult.Unhealthy("No AI provider is configured.");
        }

        var available = health.Where(h => h.IsAvailable).ToArray();

        var data = health.ToDictionary(
            h => h.ProviderKey,
            h => (object)new { available = h.IsAvailable, latencyMs = h.LatencyMs, detail = h.Detail });

        if (available.Length == 0)
        {
            return HealthCheckResult.Unhealthy("No AI provider is reachable.", data: data);
        }

        return available.Length < health.Count
            ? HealthCheckResult.Degraded($"{available.Length} of {health.Count} providers are reachable.", data: data)
            : HealthCheckResult.Healthy($"All {health.Count} providers are reachable.", data);
    }
}

/// <summary>Flags a growing backlog or dead-letter accumulation in the offline queue.</summary>
public sealed class OfflineQueueHealthCheck : IHealthCheck
{
    /// <summary>Backlog above which the queue is reported as degraded.</summary>
    public const int DegradedPendingThreshold = 500;

    private readonly IOfflineQueue _queue;

    public OfflineQueueHealthCheck(IOfflineQueue queue) => _queue = queue;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var statistics = await _queue.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);

        var data = new Dictionary<string, object>
        {
            ["pending"] = statistics.Pending,
            ["processing"] = statistics.Processing,
            ["failed"] = statistics.Failed,
            ["deadLettered"] = statistics.DeadLettered
        };

        if (statistics.Pending > DegradedPendingThreshold || statistics.DeadLettered > 0)
        {
            return HealthCheckResult.Degraded(
                $"{statistics.Pending} pending and {statistics.DeadLettered} dead-lettered request(s).", data: data);
        }

        return HealthCheckResult.Healthy("The offline queue is clear.", data);
    }
}

/// <summary>Guards against the host filling up, which would break document storage and logging.</summary>
public sealed class DiskSpaceHealthCheck : IHealthCheck
{
    public const int MinimumFreeMegabytes = 512;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var root = Path.GetPathRoot(AppContext.BaseDirectory);

            if (string.IsNullOrWhiteSpace(root))
            {
                return Task.FromResult(HealthCheckResult.Healthy("The storage root could not be determined."));
            }

            var drive = new DriveInfo(root);
            var freeMegabytes = drive.AvailableFreeSpace / 1024 / 1024;

            var data = new Dictionary<string, object> { ["freeMegabytes"] = freeMegabytes };

            return Task.FromResult(freeMegabytes < MinimumFreeMegabytes
                ? HealthCheckResult.Degraded($"Only {freeMegabytes} MB of free disk space remains.", data: data)
                : HealthCheckResult.Healthy($"{freeMegabytes} MB free.", data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Disk space could not be inspected on this platform."));
        }
    }
}
