using System.Diagnostics;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Pipeline;

/// <summary>
/// Outermost stage. Emits a structured log line per execution with the
/// correlation id attached, and masks anything that looks like a secret.
/// </summary>
public sealed class LoggingMiddleware(ILogger<LoggingMiddleware> logger) : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Logging;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["CorrelationId"] = context.CorrelationId,
            ["AgentId"] = context.AgentId,
            ["AgentName"] = context.AgentName,
            ["TenantId"] = context.TenantId,
            ["UserId"] = context.UserId,
            ["Capability"] = request.Capability
        });

        logger.LogInformation(
            "Agent execution started: {AgentName}.{Capability} args={Arguments}",
            context.AgentName, request.Capability, request.ArgumentsJson.Truncate(500).MaskSensitive());

        var result = await next(request, context).ConfigureAwait(false);

        if (result.Succeeded)
        {
            logger.LogInformation(
                "Agent execution succeeded: {AgentName}.{Capability} in {DurationMs}ms tokens={Tokens} cache={FromCache}",
                context.AgentName, request.Capability, result.DurationMs, result.Usage.TotalTokens, result.FromCache);
        }
        else
        {
            logger.LogWarning(
                "Agent execution failed: {AgentName}.{Capability} {ErrorCode} {ErrorMessage}",
                context.AgentName, request.Capability, result.ErrorCode, result.ErrorMessage);
        }

        return result;
    }
}

/// <summary>
/// Measures wall-clock duration, feeds the metrics surface, and warns when an
/// execution crosses the slow threshold.
/// </summary>
public sealed class PerformanceMiddleware(IAgentMetrics metrics, ILogger<PerformanceMiddleware> logger) : IAgentMiddleware
{
    /// <summary>Executions slower than this are logged at Warning for follow-up.</summary>
    public const int SlowThresholdMs = 5000;

    public int Order => MiddlewareOrder.Performance;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        using var activity = new Activity($"agent.{request.Capability}").Start();
        activity.SetTag("agent.id", context.AgentId);
        activity.SetTag("agent.name", context.AgentName);
        activity.SetTag("tenant.id", context.TenantId);

        var stopwatch = Stopwatch.StartNew();
        var result = await next(request, context).ConfigureAwait(false);
        stopwatch.Stop();

        var elapsed = stopwatch.ElapsedMilliseconds;
        metrics.RecordExecution(context.AgentName, request.Capability, elapsed, result.Succeeded);

        if (result.Usage.TotalTokens > 0)
        {
            metrics.RecordTokens(result.ProviderKey ?? "unknown", result.Model ?? "unknown", result.Usage.PromptTokens, result.Usage.CompletionTokens);
        }

        if (result.EstimatedCost > 0m)
        {
            metrics.RecordCost(result.ProviderKey ?? "unknown", result.EstimatedCost);
        }

        if (elapsed > SlowThresholdMs)
        {
            logger.LogWarning(
                "Slow agent execution: {AgentName}.{Capability} took {DurationMs}ms (threshold {Threshold}ms)",
                context.AgentName, request.Capability, elapsed, SlowThresholdMs);
        }

        return result.WithTiming(elapsed);
    }
}

/// <summary>
/// Confirms the execution carries an authenticated principal. Anonymous
/// execution is rejected here rather than deeper in the stack.
/// </summary>
public sealed class AuthenticationMiddleware(ILogger<AuthenticationMiddleware> logger) : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Authentication;

    public Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        if (context.UserId is null || context.UserId == Guid.Empty)
        {
            logger.LogWarning("Unauthenticated agent execution rejected for {AgentName}.{Capability}", context.AgentName, request.Capability);
            return Task.FromResult(AgentExecutionResult.Fail("auth.unauthenticated", "An authenticated principal is required to execute an agent."));
        }

        if (context.TenantId == Guid.Empty)
        {
            return Task.FromResult(AgentExecutionResult.Fail("auth.no_tenant", "The request does not carry a tenant context."));
        }

        return next(request, context);
    }
}

/// <summary>
/// Enforces the coarse permission needed to execute any agent. Capability-level
/// checks happen inside <see cref="BaseAgent.ExecuteAsync"/>, which knows the
/// per-capability requirements.
/// </summary>
public sealed class AuthorizationMiddleware(IPermissionEvaluator evaluator, ILogger<AuthorizationMiddleware> logger) : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Authorization;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        if (!context.HasPermission(Permissions.ExecuteAgent))
        {
            logger.LogWarning(
                "User {UserId} lacks {Permission} for {AgentName}", context.UserId, Permissions.ExecuteAgent, context.AgentName);
            return AgentExecutionResult.Fail("permission.denied", $"The permission '{Permissions.ExecuteAgent}' is required.");
        }

        // ABAC pass: lets deployment-specific rules (time of day, resource
        // ownership, amount thresholds) veto an otherwise-permitted call.
        var decision = await evaluator.EvaluateAsync(new PolicyEvaluationContext
        {
            UserId = context.UserId!.Value,
            Action = $"agent.execute:{request.Capability}",
            ResourceType = "agent",
            ResourceId = context.AgentId.ToString(),
            TenantId = context.TenantId,
            Attributes = new Dictionary<string, string?>
            {
                ["agent.name"] = context.AgentName,
                ["capability"] = request.Capability,
                ["time.hour"] = DateTimeOffset.UtcNow.Hour.ToString()
            }
        }, context.CancellationToken).ConfigureAwait(false);

        if (!decision.IsAllowed)
        {
            logger.LogWarning(
                "Policy '{Rule}' denied {AgentName}.{Capability} for user {UserId}: {Reason}",
                decision.MatchedRule, context.AgentName, request.Capability, context.UserId, decision.Reason);

            return AgentExecutionResult.Fail("policy.denied", decision.Reason ?? "Denied by an access policy.");
        }

        return await next(request, context).ConfigureAwait(false);
    }
}

/// <summary>Applies the per-tenant request ceiling before any expensive work starts.</summary>
public sealed class RateLimitingMiddleware(IRateLimiter limiter, IAgentMetrics metrics) : IAgentMiddleware
{
    /// <summary>Fallback ceiling when the tenant has no explicit limit configured.</summary>
    public const int DefaultLimitPerMinute = 600;

    public int Order => MiddlewareOrder.RateLimiting;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        var limit = context.Configuration.GetValue("rateLimitPerMinute", DefaultLimitPerMinute);

        var result = await limiter
            .AcquireAsync("agent", context.TenantId.ToString(), limit, TimeSpan.FromMinutes(1), context.CancellationToken)
            .ConfigureAwait(false);

        if (!result.IsAllowed)
        {
            metrics.RecordRateLimitRejection("agent");
            return AgentExecutionResult.Fail(
                "rate_limit.exceeded",
                $"The rate limit of {result.Limit} executions per minute has been reached. Retry after {result.RetryAfter?.TotalSeconds ?? 60:0}s.");
        }

        return await next(request, context).ConfigureAwait(false);
    }
}

/// <summary>
/// Checks the request against the capability's declared JSON Schema before the
/// agent runs, so schema violations produce a clear 400-style error rather than
/// an obscure failure inside the handler.
/// </summary>
public sealed class ValidationMiddleware(ILogger<ValidationMiddleware> logger) : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Validation;

    public Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        if (string.IsNullOrWhiteSpace(request.Capability))
        {
            return Task.FromResult(AgentExecutionResult.Fail("validation.capability_required", "A capability name is required."));
        }

        if (!string.IsNullOrWhiteSpace(request.ArgumentsJson))
        {
            try
            {
                using var _ = JsonDocument.Parse(request.ArgumentsJson);
            }
            catch (JsonException ex)
            {
                logger.LogWarning("Malformed arguments for {Capability}: {Message}", request.Capability, ex.Message);
                return Task.FromResult(AgentExecutionResult.Fail("validation.arguments_malformed", $"Arguments are not valid JSON: {ex.Message}"));
            }
        }

        var schema = context.GetItem<string>("capability.inputSchema");
        if (!string.IsNullOrWhiteSpace(schema))
        {
            var errors = JsonSchemaValidator.Validate(request.ArgumentsJson, schema);
            if (errors.Count > 0)
            {
                return Task.FromResult(AgentExecutionResult.Fail(
                    "validation.schema", $"Arguments do not satisfy the capability schema: {string.Join("; ", errors)}"));
            }
        }

        return next(request, context);
    }
}

/// <summary>
/// Serves repeat executions of cacheable capabilities from the distributed
/// cache. Only successful, non-streaming results are stored.
/// </summary>
public sealed class CachingMiddleware(ICacheService cache, IAgentMetrics metrics, ILogger<CachingMiddleware> logger) : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Caching;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        var cacheable = context.GetItem<bool?>("capability.cacheable") ?? false;

        if (!cacheable || request.BypassCache || request.Stream)
        {
            return await next(request, context).ConfigureAwait(false);
        }

        var seconds = context.GetItem<int?>("capability.cacheSeconds") ?? 300;
        var key = BuildKey(context, request);

        var cached = await cache.GetAsync<AgentExecutionResult>(key, context.CancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            metrics.RecordCacheHit("agent-execution", true);
            logger.LogDebug("Cache hit for {AgentName}.{Capability}", context.AgentName, request.Capability);
            return cached with { FromCache = true };
        }

        metrics.RecordCacheHit("agent-execution", false);
        var result = await next(request, context).ConfigureAwait(false);

        if (result.Succeeded && !result.Queued)
        {
            await cache.SetAsync(key, result, TimeSpan.FromSeconds(seconds), null, context.CancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Tenant is part of the key so one tenant can never read another's cached
    /// answer, and the prefix allows bulk invalidation per tenant.
    /// </summary>
    private static string BuildKey(AgentContext context, AgentExecutionRequest request)
    {
        var fingerprint = $"{context.AgentId}|{request.Capability}|{request.ArgumentsJson}|{request.Prompt}".ToSha256();
        return $"{CacheKeys.TenantPrefix(context.TenantId)}exec:{fingerprint}";
    }
}

/// <summary>
/// Trips after repeated failures of the same agent+capability, so a persistently
/// broken downstream stops consuming request threads. Half-opens after the
/// break interval to probe recovery.
/// </summary>
public sealed class CircuitBreakerMiddleware(ILogger<CircuitBreakerMiddleware> logger) : IAgentMiddleware
{
    public const int FailureThreshold = 5;

    private static readonly TimeSpan BreakDuration = TimeSpan.FromSeconds(30);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CircuitState> Circuits = new();

    public int Order => MiddlewareOrder.CircuitBreaker;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        var key = $"{context.AgentId}:{request.Capability}";
        var circuit = Circuits.GetOrAdd(key, _ => new CircuitState());

        if (circuit.IsOpen(DateTimeOffset.UtcNow))
        {
            logger.LogWarning("Circuit open for {Key}; short-circuiting execution", key);
            return AgentExecutionResult.Fail(
                "circuit.open",
                $"The circuit for '{request.Capability}' is open after repeated failures. Retry after {BreakDuration.TotalSeconds:0}s.");
        }

        var result = await next(request, context).ConfigureAwait(false);

        if (result.Succeeded)
        {
            circuit.RecordSuccess();
        }
        else if (IsCircuitWorthy(result.ErrorCode))
        {
            circuit.RecordFailure(FailureThreshold, BreakDuration);
        }

        return result;
    }

    /// <summary>
    /// Only infrastructure-shaped failures count towards the circuit. A denied
    /// permission or a bad argument is the caller's problem, not a sick dependency.
    /// </summary>
    private static bool IsCircuitWorthy(string? errorCode)
        => errorCode is not null &&
           !errorCode.StartsWith("permission.", StringComparison.Ordinal) &&
           !errorCode.StartsWith("validation.", StringComparison.Ordinal) &&
           !errorCode.StartsWith("policy.", StringComparison.Ordinal) &&
           !errorCode.StartsWith("capability.", StringComparison.Ordinal);

    private sealed class CircuitState
    {
        private readonly Lock _gate = new();
        private int _consecutiveFailures;
        private DateTimeOffset? _openedUntil;

        public bool IsOpen(DateTimeOffset now)
        {
            lock (_gate)
            {
                if (_openedUntil is null)
                {
                    return false;
                }

                if (_openedUntil > now)
                {
                    return true;
                }

                // Half-open: allow one probe through and reset the counter.
                _openedUntil = null;
                _consecutiveFailures = 0;
                return false;
            }
        }

        public void RecordSuccess()
        {
            lock (_gate)
            {
                _consecutiveFailures = 0;
                _openedUntil = null;
            }
        }

        public void RecordFailure(int threshold, TimeSpan breakDuration)
        {
            lock (_gate)
            {
                _consecutiveFailures++;
                if (_consecutiveFailures >= threshold)
                {
                    _openedUntil = DateTimeOffset.UtcNow.Add(breakDuration);
                }
            }
        }
    }
}

/// <summary>
/// Retries transient failures with exponential backoff and jitter. Sits inside
/// the circuit breaker so a tripped circuit is not retried.
/// </summary>
public sealed class RetryMiddleware(ILogger<RetryMiddleware> logger) : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Retry;

    /// <summary>Error codes worth retrying; everything else fails fast.</summary>
    private static readonly HashSet<string> RetryableCodes = new(StringComparer.Ordinal)
    {
        "provider.unavailable",
        "provider.timeout",
        "provider.rate_limited",
        "execution.timeout",
        "data.transient"
    };

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        var maxRetries = context.Configuration.MaxRetries;
        AgentExecutionResult result;
        var attempt = 0;

        while (true)
        {
            result = await next(request, context).ConfigureAwait(false);

            if (result.Succeeded || attempt >= maxRetries || !IsRetryable(result.ErrorCode))
            {
                return result;
            }

            attempt++;

            // Exponential backoff with full jitter, capped so a retry storm
            // cannot hold a request thread for minutes.
            var baseDelay = Math.Min(8000, Math.Pow(2, attempt) * 200);
            var delay = TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * baseDelay);

            logger.LogInformation(
                "Retry {Attempt}/{Max} for {AgentName}.{Capability} after {ErrorCode}; waiting {Delay}ms",
                attempt, maxRetries, context.AgentName, request.Capability, result.ErrorCode, delay.TotalMilliseconds);

            try
            {
                await Task.Delay(delay, context.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return AgentExecutionResult.Fail("execution.cancelled", "The execution was cancelled while waiting to retry.");
            }
        }
    }

    private static bool IsRetryable(string? errorCode) => errorCode is not null && RetryableCodes.Contains(errorCode);
}

/// <summary>
/// Innermost stage. Normalises the request on the way in and the result on the
/// way out - the natural place to redact output, enforce a response envelope,
/// or translate content for a locale.
/// </summary>
public sealed class TransformationMiddleware : IAgentMiddleware
{
    public int Order => MiddlewareOrder.Transformation;

    public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
    {
        var normalised = request.ArgumentsJson.IsNullOrWhiteSpace()
            ? request with { ArgumentsJson = "{}" }
            : request;

        var result = await next(normalised, context).ConfigureAwait(false);

        // Never let raw secrets escape in an agent's textual output.
        if (result.Succeeded && result.Output is not null)
        {
            var masked = result.Output.MaskSensitive();
            if (!string.Equals(masked, result.Output, StringComparison.Ordinal))
            {
                result = result with { Output = masked };
            }
        }

        return result;
    }
}

/// <summary>
/// Minimal JSON Schema check covering the subset the capability schemas use:
/// <c>type</c>, <c>required</c> and per-property <c>type</c>. Deliberately small -
/// swap in a full validator if richer schemas are needed.
/// </summary>
public static class JsonSchemaValidator
{
    public static IReadOnlyList<string> Validate(string json, string schema)
    {
        var errors = new List<string>();

        JsonDocument document;
        JsonDocument schemaDocument;

        try
        {
            document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            schemaDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(schema) ? "{}" : schema);
        }
        catch (JsonException ex)
        {
            return [$"unparsable JSON ({ex.Message})"];
        }

        using (document)
        using (schemaDocument)
        {
            var root = document.RootElement;
            var schemaRoot = schemaDocument.RootElement;

            if (schemaRoot.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in required.EnumerateArray())
                {
                    var name = element.GetString();
                    if (name is not null && !root.TryGetProperty(name, out _))
                    {
                        errors.Add($"'{name}' is required");
                    }
                }
            }

            if (schemaRoot.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in properties.EnumerateObject())
                {
                    if (!root.TryGetProperty(property.Name, out var value) ||
                        !property.Value.TryGetProperty("type", out var expectedType))
                    {
                        continue;
                    }

                    var expected = expectedType.GetString();
                    if (expected is not null && !Matches(value.ValueKind, expected))
                    {
                        errors.Add($"'{property.Name}' should be {expected} but was {value.ValueKind.ToString().ToLowerInvariant()}");
                    }
                }
            }
        }

        return errors;
    }

    private static bool Matches(JsonValueKind kind, string expectedType) => expectedType.ToLowerInvariant() switch
    {
        "string" => kind == JsonValueKind.String,
        "number" or "integer" => kind == JsonValueKind.Number,
        "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
        "object" => kind == JsonValueKind.Object,
        "array" => kind == JsonValueKind.Array,
        "null" => kind == JsonValueKind.Null,
        _ => true
    };
}
