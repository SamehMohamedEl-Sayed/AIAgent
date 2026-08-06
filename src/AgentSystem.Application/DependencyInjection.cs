using System.Reflection;
using AgentSystem.Application.Agents;
using AgentSystem.Application.Agents.Implementations;
using AgentSystem.Application.Agents.Pipeline;
using AgentSystem.Application.Common.Behaviors;
using AgentSystem.Domain.Enums;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace AgentSystem.Application;

public static class ApplicationServiceCollectionExtensions
{
    /// <summary>
    /// Registers MediatR, validators, mappings, the agent runtime and the agent
    /// execution pipeline.
    ///
    /// To add a pipeline stage, register your own <see cref="IAgentMiddleware"/>
    /// after this call - the pipeline picks up every registered middleware and
    /// orders them by <see cref="IAgentMiddleware.Order"/>.
    /// </summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        var assembly = Assembly.GetExecutingAssembly();

        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssembly(assembly);

            // Order matters: the first registered behaviour is the outermost.
            configuration.AddOpenBehavior(typeof(LoggingBehavior<,>));
            configuration.AddOpenBehavior(typeof(PerformanceBehavior<,>));
            configuration.AddOpenBehavior(typeof(AuthorizationBehavior<,>));
            configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            configuration.AddOpenBehavior(typeof(CachingBehavior<,>));
            configuration.AddOpenBehavior(typeof(TransactionBehavior<,>));
        });

        services.AddValidatorsFromAssembly(assembly, includeInternalTypes: true);
        services.AddAutoMapper(assembly);

        services.AddSingleton<IAgentFactory, AgentFactory>();
        services.AddSingleton<IAgentRegistry, AgentRegistry>();
        services.AddScoped<IAgentLifecycleManager, AgentLifecycleManager>();
        services.AddScoped<IAgentRuntime, AgentRuntime>();
        services.AddScoped<IAgentPipeline, AgentPipeline>();

        services.AddAgentPipelineDefaults();
        services.AddBuiltInAgents();

        return services;
    }

    /// <summary>
    /// The stock middleware chain. Remove a line here to drop a stage, or add
    /// your own <see cref="IAgentMiddleware"/> registration to insert one.
    /// </summary>
    public static IServiceCollection AddAgentPipelineDefaults(this IServiceCollection services)
    {
        services.AddScoped<IAgentMiddleware, LoggingMiddleware>();
        services.AddScoped<IAgentMiddleware, PerformanceMiddleware>();
        services.AddScoped<IAgentMiddleware, AuthenticationMiddleware>();
        services.AddScoped<IAgentMiddleware, AuthorizationMiddleware>();
        services.AddScoped<IAgentMiddleware, RateLimitingMiddleware>();
        services.AddScoped<IAgentMiddleware, ValidationMiddleware>();
        services.AddScoped<IAgentMiddleware, CachingMiddleware>();
        services.AddScoped<IAgentMiddleware, CircuitBreakerMiddleware>();
        services.AddScoped<IAgentMiddleware, RetryMiddleware>();
        services.AddScoped<IAgentMiddleware, TransformationMiddleware>();
        return services;
    }

    /// <summary>
    /// Agents shipped in the box. Custom agents are registered the same way -
    /// see the customisation guide, "Adding a new agent type".
    /// </summary>
    public static IServiceCollection AddBuiltInAgents(this IServiceCollection services)
    {
        services.AddTransient<WakalaAgent>();
        services.AddTransient<CustomerServiceAgent>();
        services.AddTransient<GenericAgent>();
        return services;
    }

    /// <summary>
    /// Maps agent types to their implementations. Called once at startup after
    /// the container is built.
    /// </summary>
    public static IServiceProvider RegisterAgentTypes(this IServiceProvider provider)
    {
        var factory = provider.GetRequiredService<IAgentFactory>();

        factory.RegisterAgentType(AgentType.Wakala, typeof(WakalaAgent));
        factory.RegisterAgentType(AgentType.CustomerService, typeof(CustomerServiceAgent));
        factory.RegisterAgentType(AgentType.Custom, typeof(GenericAgent));

        // The remaining spec'd types default to the configuration-driven agent
        // until a bespoke implementation is supplied.
        factory.RegisterAgentType(AgentType.DataAnalysis, typeof(GenericAgent));
        factory.RegisterAgentType(AgentType.ReportGeneration, typeof(GenericAgent));
        factory.RegisterAgentType(AgentType.WorkflowAutomation, typeof(GenericAgent));

        return provider;
    }
}
