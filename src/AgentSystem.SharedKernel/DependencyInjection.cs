using AgentSystem.SharedKernel.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgentSystem.SharedKernel;

public static class SharedKernelServiceCollectionExtensions
{
    /// <summary>
    /// Registers the ambient primitives every layer depends on. Register-if-missing
    /// semantics let a host (or a test) substitute its own implementation first.
    /// </summary>
    public static IServiceCollection AddSharedKernel(this IServiceCollection services)
    {
        services.TryAddSingleton<IDateTimeProvider, SystemDateTimeProvider>();
        services.TryAddScoped<ICorrelationContext, CorrelationContext>();
        return services;
    }
}
