using System.Diagnostics;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Extensions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Common.Behaviors;

/// <summary>
/// Logs every request with its correlation id and duration. Registered first so
/// it wraps everything else.
/// </summary>
public sealed class LoggingBehavior<TRequest, TResponse>(
    ILogger<LoggingBehavior<TRequest, TResponse>> logger,
    ICurrentUser currentUser,
    ICorrelationContext correlation)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var requestName = typeof(TRequest).Name;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["CorrelationId"] = correlation.CorrelationId,
            ["UserId"] = currentUser.UserId,
            ["TenantId"] = currentUser.TenantId,
            ["Request"] = requestName
        });

        logger.LogInformation("Handling {RequestName}", requestName);

        try
        {
            var response = await next().ConfigureAwait(false);
            logger.LogInformation("Handled {RequestName}", requestName);
            return response;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception in {RequestName}: {Message}", requestName, ex.Message.MaskSensitive());
            throw;
        }
    }
}

/// <summary>
/// Runs every registered FluentValidation validator for the request and throws
/// a single aggregated <see cref="ValidationException"/> when any rule fails.
/// </summary>
public sealed class ValidationBehavior<TRequest, TResponse>(IEnumerable<IValidator<TRequest>> validators)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var applicable = validators.ToArray();
        if (applicable.Length == 0)
        {
            return await next().ConfigureAwait(false);
        }

        var context = new ValidationContext<TRequest>(request);

        var results = await Task.WhenAll(
            applicable.Select(v => v.ValidateAsync(context, cancellationToken))).ConfigureAwait(false);

        var failures = results.SelectMany(r => r.Errors).Where(f => f is not null).ToArray();

        if (failures.Length > 0)
        {
            throw new ValidationException(failures);
        }

        return await next().ConfigureAwait(false);
    }
}

/// <summary>Warns when a handler exceeds the slow threshold so hot spots surface in logs.</summary>
public sealed class PerformanceBehavior<TRequest, TResponse>(
    ILogger<PerformanceBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public const int SlowThresholdMs = 2000;

    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var response = await next().ConfigureAwait(false);
        stopwatch.Stop();

        if (stopwatch.ElapsedMilliseconds > SlowThresholdMs)
        {
            logger.LogWarning(
                "Slow request {RequestName} took {ElapsedMs}ms (threshold {Threshold}ms)",
                typeof(TRequest).Name, stopwatch.ElapsedMilliseconds, SlowThresholdMs);
        }

        return response;
    }
}

/// <summary>
/// Serves queries that implement <see cref="ICacheableQuery"/> from the
/// distributed cache. Commands are never cached.
/// </summary>
public sealed class CachingBehavior<TRequest, TResponse>(
    ICacheService cache,
    IAgentMetrics metrics,
    ILogger<CachingBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not ICacheableQuery cacheable)
        {
            return await next().ConfigureAwait(false);
        }

        var cached = await cache.GetAsync<TResponse>(cacheable.CacheKey, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            metrics.RecordCacheHit(typeof(TRequest).Name, true);
            logger.LogDebug("Cache hit for {RequestName} key {Key}", typeof(TRequest).Name, cacheable.CacheKey);
            return cached;
        }

        metrics.RecordCacheHit(typeof(TRequest).Name, false);
        var response = await next().ConfigureAwait(false);

        if (response is not null)
        {
            await cache.SetAsync(cacheable.CacheKey, response, cacheable.CacheDuration ?? TimeSpan.FromMinutes(5), null, cancellationToken)
                .ConfigureAwait(false);
        }

        return response;
    }
}

/// <summary>
/// Wraps commands marked <see cref="ITransactionalCommand"/> in an explicit
/// database transaction, so a multi-aggregate command commits atomically.
/// </summary>
public sealed class TransactionBehavior<TRequest, TResponse>(
    IUnitOfWork unitOfWork,
    ILogger<TransactionBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not ITransactionalCommand || unitOfWork.HasActiveTransaction)
        {
            return await next().ConfigureAwait(false);
        }

        using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var response = await next().ConfigureAwait(false);
            await unitOfWork.CommitAsync(cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Rolling back transaction for {RequestName}", typeof(TRequest).Name);
            await unitOfWork.RollbackAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>
/// Enforces the permission declared by <see cref="IAuthorizedRequest"/> before
/// the handler runs.
/// </summary>
public sealed class AuthorizationBehavior<TRequest, TResponse>(
    ICurrentUser currentUser,
    IPermissionEvaluator evaluator)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not IAuthorizedRequest authorized)
        {
            return await next().ConfigureAwait(false);
        }

        if (currentUser.UserId is not { } userId)
        {
            throw new UnauthorizedAccessException("An authenticated principal is required.");
        }

        var allowed = await evaluator.HasPermissionAsync(userId, authorized.RequiredPermission, cancellationToken).ConfigureAwait(false);

        if (!allowed)
        {
            throw new Domain.Exceptions.PermissionDeniedException(authorized.RequiredPermission);
        }

        return await next().ConfigureAwait(false);
    }
}
