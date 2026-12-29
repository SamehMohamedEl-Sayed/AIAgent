using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AgentSystem.Domain.Exceptions;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.AspNetCore.Mvc;
using FluentValidation;

namespace AgentSystem.API.Middleware;

/// <summary>
/// Establishes a correlation id for the request: honours an inbound
/// <c>X-Correlation-Id</c> so a caller can trace across services, otherwise
/// mints one. The value is echoed back and attached to the log scope and the
/// current trace.
/// </summary>
public sealed class CorrelationIdMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlation)
    {
        var inbound = context.Request.Headers[HttpHeaders.CorrelationId].FirstOrDefault();

        // IsSafe already rejects line breaks. Removing them here as well makes that
        // visible to static analysis, which can't follow the character check.
        var correlationId = IsSafe(inbound)
            ? inbound!.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal)
            : Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");

        correlation.Set(correlationId);

        // Set on the response before the body starts, or the header is lost.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HttpHeaders.CorrelationId] = correlationId;
            return Task.CompletedTask;
        });

        Activity.Current?.SetTag("correlation.id", correlationId);

        using (_logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlationId }))
        {
            await _next(context).ConfigureAwait(false);
        }
    }

    // The value reaches logs, traces and a response header, so anything that
    // does not look like an identifier is replaced instead of being echoed.
    private static bool IsSafe(string? value)
        => value is { Length: > 0 and <= 128 }
           && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
}

/// <summary>
/// Resolves the tenant for the request, in order of precedence:
/// the <c>tenant_id</c> claim, then the <c>X-Tenant-Id</c> header (accepted only
/// for platform administrators, so a caller cannot address another tenant by
/// asking).
/// </summary>
public sealed class TenantResolutionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TenantResolutionMiddleware> _logger;

    public TenantResolutionMiddleware(RequestDelegate next, ILogger<TenantResolutionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, ITenantContext tenantContext, ICurrentUser currentUser)
    {
        if (currentUser.TenantId is { } claimTenant)
        {
            tenantContext.SetTenant(claimTenant);
        }
        else if (context.Request.Headers.TryGetValue(HttpHeaders.TenantId, out var header) &&
                 Guid.TryParse(header.FirstOrDefault(), out var headerTenant))
        {
            if (currentUser.HasPermission(Permissions.ConfigureSystem))
            {
                tenantContext.SetTenant(headerTenant);
                _logger.LogInformation(
                    "Platform administrator {UserId} is acting in tenant {TenantId}", currentUser.UserId, headerTenant);
            }
            else
            {
                _logger.LogWarning(
                    "Ignoring {Header} from user {UserId}: administrator rights are required to select a tenant",
                    HttpHeaders.TenantId, currentUser.UserId);
            }
        }

        await _next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// Converts unhandled exceptions into RFC 7807 problem responses.
///
/// Domain and validation failures map onto specific 4xx codes; anything else
/// becomes a 500 whose body carries only the correlation id, so internal detail
/// never reaches a client.
/// </summary>
public sealed class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;
    private readonly IHostEnvironment _environment;

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger, IHostEnvironment environment)
    {
        _next = next;
        _logger = logger;
        _environment = environment;
    }

    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlation)
    {
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (context.Response.HasStarted)
            {
                // Too late to replace the response; let it fail and record why.
                _logger.LogError(ex, "Exception after the response had started");
                throw;
            }

            await WriteProblemAsync(context, ex, correlation.CorrelationId).ConfigureAwait(false);
        }
    }

    private async Task WriteProblemAsync(HttpContext context, Exception exception, string correlationId)
    {
        var (status, title, detail, errors) = Map(exception);

        if (status >= 500)
        {
            _logger.LogError(exception, "Unhandled exception: {Message}", exception.Message.MaskSensitive());
        }
        else
        {
            _logger.LogWarning("Request rejected ({Status}): {Message}", status, exception.Message);
        }

        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Instance = context.Request.Path,
            Type = $"https://httpstatuses.io/{status}"
        };

        problem.Extensions["correlationId"] = correlationId;

        if (errors is not null)
        {
            problem.Extensions["errors"] = errors;
        }

        if (exception is DomainException domain)
        {
            problem.Extensions["code"] = domain.Code;
        }

        // Stack traces are development-only.
        if (_environment.IsDevelopment() && status >= 500)
        {
            problem.Extensions["exception"] = exception.ToString();
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";

        await context.Response
            .WriteAsync(JsonSerializer.Serialize(problem, JsonDefaults.Options))
            .ConfigureAwait(false);
    }

    private static (int Status, string Title, string Detail, IDictionary<string, string[]>? Errors) Map(Exception exception)
        => exception switch
        {
            ValidationException validation => (
                (int)HttpStatusCode.BadRequest,
                "One or more validation errors occurred.",
                "The request did not pass validation.",
                validation.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray())),

            DomainValidationException domain => (
                (int)HttpStatusCode.BadRequest, "Invalid request.", domain.Message, null),

            EntityNotFoundException notFound => (
                (int)HttpStatusCode.NotFound, "Resource not found.", notFound.Message, null),

            InvalidStateTransitionException transition => (
                (int)HttpStatusCode.Conflict, "Invalid state transition.", transition.Message, null),

            BusinessRuleViolationException rule => (
                (int)HttpStatusCode.Conflict, "Business rule violated.", rule.Message, null),

            PermissionDeniedException denied => (
                (int)HttpStatusCode.Forbidden, "Permission denied.", denied.Message, null),

            UnauthorizedAccessException => (
                (int)HttpStatusCode.Unauthorized, "Authentication required.", "A valid credential is required.", null),

            OperationCanceledException => (
                499, "Client closed request.", "The request was cancelled by the caller.", null),

            TimeoutException => (
                (int)HttpStatusCode.GatewayTimeout, "Upstream timeout.", "A dependency did not respond in time.", null),

            _ => (
                (int)HttpStatusCode.InternalServerError,
                "An unexpected error occurred.",
                "The request could not be completed. Quote the correlation id when reporting this.",
                null)
        };
}

/// <summary>
/// Applies the tenant-wide request ceiling and publishes the standard
/// <c>X-RateLimit-*</c> headers so clients can self-throttle.
/// </summary>
public sealed class RateLimitingMiddleware
{
    private readonly RequestDelegate _next;

    public RateLimitingMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(
        HttpContext context,
        Application.Common.Interfaces.IRateLimiter limiter,
        ICurrentUser currentUser,
        IConfiguration configuration)
    {
        // Health and metrics endpoints must stay reachable under load.
        if (context.Request.Path.StartsWithSegments("/health") ||
            context.Request.Path.StartsWithSegments("/metrics"))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var scopeKey = currentUser.TenantId?.ToString()
                       ?? currentUser.UserId?.ToString()
                       ?? context.Connection.RemoteIpAddress?.ToString()
                       ?? "anonymous";

        var limit = configuration.GetValue("Security:DefaultRateLimitPerMinute", 600);

        var result = await limiter
            .AcquireAsync("http", scopeKey, limit, TimeSpan.FromMinutes(1), context.RequestAborted)
            .ConfigureAwait(false);

        context.Response.Headers[HttpHeaders.RateLimitLimit] = result.Limit.ToString();
        context.Response.Headers[HttpHeaders.RateLimitRemaining] = result.Remaining.ToString();
        context.Response.Headers[HttpHeaders.RateLimitReset] = result.ResetsAt.ToUnixTimeSeconds().ToString();

        if (!result.IsAllowed)
        {
            context.Response.StatusCode = (int)HttpStatusCode.TooManyRequests;
            context.Response.Headers.RetryAfter = ((int)(result.RetryAfter?.TotalSeconds ?? 60)).ToString();
            context.Response.ContentType = "application/problem+json";

            await context.Response.WriteAsync(JsonSerializer.Serialize(new ProblemDetails
            {
                Status = (int)HttpStatusCode.TooManyRequests,
                Title = "Rate limit exceeded.",
                Detail = $"The limit of {result.Limit} requests per minute has been reached."
            }, JsonDefaults.Options)).ConfigureAwait(false);

            return;
        }

        await _next(context).ConfigureAwait(false);
    }
}

/// <summary>Adds the standard hardening headers to every response.</summary>
public sealed class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;

        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-XSS-Protection"] = "0";
        headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";

        // The API returns JSON only, so everything is locked down by default.
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";

        if (context.Request.IsHttps)
        {
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        }

        await _next(context).ConfigureAwait(false);
    }
}

public static class MiddlewareExtensions
{
    /// <summary>
    /// Registers the custom middleware in the order they must run: security
    /// headers first, then correlation, then error handling, then tenancy.
    /// </summary>
    public static IApplicationBuilder UseAgentSystemMiddleware(this IApplicationBuilder app)
    {
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        return app;
    }
}
