using System.Reflection;
using AgentSystem.API.Authentication;
using AgentSystem.API.Configuration;
using AgentSystem.API.Hubs;
using AgentSystem.API.Middleware;
using AgentSystem.API.Services;
using AgentSystem.Application;
using AgentSystem.Application.Agents;
using AgentSystem.Application.Agents.Implementations;
using AgentSystem.Infrastructure;
using AgentSystem.Infrastructure.Persistence;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using Asp.Versioning;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

// Bootstrap logger: captures failures that happen before configuration is read.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Serilog is configured entirely from appsettings so sinks (Seq,
    // Elasticsearch, files) can be changed without touching code.
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithEnvironmentName()
        .Enrich.WithMachineName()
        .Enrich.WithProperty("Application", Telemetry.ServiceName));

    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<ICurrentUser, CurrentUser>();
    builder.Services.AddScoped<ITenantContext, TenantContext>();

    builder.Services.AddApplication();
    builder.Services.AddInfrastructure(builder.Configuration);

    builder.Services.AddApiSecurity(builder.Configuration);
    builder.Services.AddApiVersioningAndDocs();
    builder.Services.AddApiHealthChecks(builder.Configuration);
    builder.Services.AddApiTelemetry(builder.Configuration);

    builder.Services.AddSignalR();

    builder.Services.AddControllers()
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            options.JsonSerializerOptions.DefaultIgnoreCondition =
                System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        });

    builder.Services.AddCors(options => options.AddPolicy("default", policy =>
    {
        var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];

        if (origins.Length == 0)
        {
            // No configured origins means browser clients are not expected;
            // stay closed rather than defaulting to permissive.
            policy.DisallowCredentials();
            return;
        }

        policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
    }));

    builder.Services.AddProblemDetails();

    var app = builder.Build();

    // -----------------------------------------------------------------------
    // Pipeline
    // -----------------------------------------------------------------------

    app.UseSerilogRequestLogging(options =>
    {
        options.EnrichDiagnosticContext = (diagnostic, context) =>
        {
            diagnostic.Set("CorrelationId", context.Response.Headers[HttpHeaders.CorrelationId].FirstOrDefault());
            diagnostic.Set("TenantId", context.User.FindFirst(AppClaimTypes.TenantId)?.Value);
        };
    });

    app.UseAgentSystemMiddleware();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI(ui =>
        {
            foreach (var description in app.DescribeApiVersions())
            {
                ui.SwaggerEndpoint($"/swagger/{description.GroupName}/swagger.json", description.GroupName.ToUpperInvariant());
            }

            ui.DisplayRequestDuration();
        });
    }
    else
    {
        app.UseHsts();
    }

    app.UseHttpsRedirection();
    app.UseCors("default");

    app.UseAuthentication();
    app.UseMiddleware<TenantResolutionMiddleware>();
    app.UseMiddleware<AgentSystem.API.Middleware.RateLimitingMiddleware>();
    app.UseAuthorization();

    app.MapControllers();
    app.MapHub<AgentStreamHub>("/hubs/agents");

    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        // Liveness answers "is the process up", so no dependency is checked.
        Predicate = _ => false,
        ResponseWriter = HealthCheckResponseWriter.WriteAsync
    }).AllowAnonymous();

    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready"),
        ResponseWriter = HealthCheckResponseWriter.WriteAsync
    }).AllowAnonymous();

    app.MapHealthChecks("/health", new HealthCheckOptions
    {
        ResponseWriter = HealthCheckResponseWriter.WriteAsync
    }).AllowAnonymous();

    // -----------------------------------------------------------------------
    // Startup work
    // -----------------------------------------------------------------------

    app.Services.RegisterAgentTypes();

    using (var scope = app.Services.CreateScope())
    {
        var services = scope.ServiceProvider;

        // Discovery picks up agent classes in any loaded assembly, so a plug-in
        // dropped into the output directory becomes usable without a code change.
        services.GetRequiredService<IAgentRegistry>()
            .DiscoverAgents(typeof(WakalaAgent).Assembly, Assembly.GetExecutingAssembly());

        await InitialiseDatabaseAsync(services, app.Configuration, app.Environment).ConfigureAwait(false);
    }

    Log.Information("AgentSystem API started in {Environment}", app.Environment.EnvironmentName);

    await app.RunAsync().ConfigureAwait(false);
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "The host terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync().ConfigureAwait(false);
}

// Applies migrations, prepares the vector index and seeds baseline data.
//
// Migration on start is convenient for development and containers; for
// production prefer the migration bundle produced by
// scripts/database/manage-migrations.ps1 -Action bundle, so schema changes stay
// a deliberate, auditable deployment step.
static async Task InitialiseDatabaseAsync(IServiceProvider services, IConfiguration configuration, IHostEnvironment environment)
{
    var logger = services.GetRequiredService<ILogger<Program>>();

    try
    {
        var context = services.GetRequiredService<ApplicationDbContext>();

        if (context.Database.IsRelational())
        {
            if (configuration.GetValue("Infrastructure:MigrateOnStartup", environment.IsDevelopment()))
            {
                // No migration is committed yet, so a new database is created from
                // the model. MigrateAsync takes over once the first one exists.
                if (context.Database.GetMigrations().Any())
                {
                    await context.Database.MigrateAsync().ConfigureAwait(false);
                    logger.LogInformation("Database migrations applied");
                }
                else
                {
                    await context.Database.EnsureCreatedAsync().ConfigureAwait(false);
                    logger.LogInformation("Database schema created from the model");
                }
            }
        }
        else
        {
            await context.Database.EnsureCreatedAsync().ConfigureAwait(false);
        }

        // The offline queue has its own SQLite store; create it if absent.
        var queueFactory = services.GetRequiredService<IDbContextFactory<AgentSystem.Infrastructure.Offline.OfflineQueueDbContext>>();
        await using (var queueContext = await queueFactory.CreateDbContextAsync().ConfigureAwait(false))
        {
            await queueContext.Database.EnsureCreatedAsync().ConfigureAwait(false);
        }

        await services.GetRequiredService<AgentSystem.Application.Common.Interfaces.IVectorStore>()
            .EnsureIndexAsync()
            .ConfigureAwait(false);

        if (configuration.GetValue("Infrastructure:SeedOnStartup", environment.IsDevelopment()))
        {
            var seeder = services.GetRequiredService<DatabaseSeeder>();

            await seeder.SeedAsync(
                configuration["Seed:AdminEmail"] ?? "admin@agentsystem.local",
                configuration["Seed:AdminPassword"] ?? "ChangeMe!123",
                CancellationToken.None).ConfigureAwait(false);
        }
    }
    catch (Exception ex)
    {
        // A database that is not yet reachable should not prevent the process
        // from starting: readiness stays red until it recovers.
        logger.LogError(ex, "Database initialisation failed; the service will start with readiness degraded");
    }
}

/// <summary>Exposed so the integration test host can reference the entry point assembly.</summary>
public partial class Program;
