using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Webhooks;

/// <summary>
/// Fans an event out to every matching subscription and delivers it
/// asynchronously with signing, retries and a per-endpoint circuit breaker.
///
/// Deliveries are persisted before being attempted, so a crash mid-flight does
/// not lose the notification - the background processor picks it up.
/// </summary>
public sealed class WebhookDispatcher : IWebhookDispatcher
{
    /// <summary>Signatures older than this are rejected by a well-behaved receiver.</summary>
    public const int SignatureToleranceSeconds = 300;

    private const int MaxResponseBodyChars = 2000;

    private readonly IWebhookSubscriptionRepository _subscriptions;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISecretProtector _protector;
    private readonly ICurrentUser _currentUser;
    private readonly IRateLimiter _rateLimiter;
    private readonly ILogger<WebhookDispatcher> _logger;

    public WebhookDispatcher(
        IWebhookSubscriptionRepository subscriptions,
        IUnitOfWork unitOfWork,
        IHttpClientFactory httpClientFactory,
        ISecretProtector protector,
        ICurrentUser currentUser,
        IRateLimiter rateLimiter,
        ILogger<WebhookDispatcher> logger)
    {
        _subscriptions = subscriptions;
        _unitOfWork = unitOfWork;
        _httpClientFactory = httpClientFactory;
        _protector = protector;
        _currentUser = currentUser;
        _rateLimiter = rateLimiter;
        _logger = logger;
    }

    public async Task DispatchAsync(string eventType, object payload, Guid? tenantId = null, CancellationToken cancellationToken = default)
    {
        var scope = tenantId ?? _currentUser.TenantId;

        if (scope is null)
        {
            _logger.LogDebug("Skipping webhook fan-out for {EventType}: no tenant context", eventType);
            return;
        }

        var subscribers = await _subscriptions
            .GetSubscribersAsync(scope.Value, eventType, cancellationToken)
            .ConfigureAwait(false);

        if (subscribers.Count == 0)
        {
            return;
        }

        var body = JsonSerializer.Serialize(new
        {
            eventType,
            eventId = Guid.NewGuid(),
            occurredOn = DateTimeOffset.UtcNow,
            tenantId = scope,
            data = payload
        }, JsonDefaults.Options);

        var eventId = Guid.NewGuid();

        foreach (var subscription in subscribers)
        {
            if (!MatchesFilter(subscription.Filter, body))
            {
                continue;
            }

            subscription.BeginDelivery(eventType, eventId, body);
            _subscriptions.Update(subscription);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Queued {EventType} for {Count} webhook subscriber(s)", eventType, subscribers.Count);
    }

    /// <summary>
    /// Drains due deliveries, honouring each subscription's rate limit and
    /// circuit state. Driven by a background service.
    /// </summary>
    public async Task<int> ProcessPendingAsync(int maxItems, CancellationToken cancellationToken = default)
    {
        var deliveries = await _subscriptions.GetPendingDeliveriesAsync(maxItems, cancellationToken).ConfigureAwait(false);

        if (deliveries.Count == 0)
        {
            return 0;
        }

        var processed = 0;

        foreach (var delivery in deliveries)
        {
            var subscription = await _subscriptions.GetByIdAsync(delivery.SubscriptionId, cancellationToken).ConfigureAwait(false);

            if (subscription is null || !subscription.IsActive)
            {
                delivery.RecordFailure(null, "The subscription is inactive or has been removed.", 0, 0);
                continue;
            }

            if (subscription.IsCircuitOpen)
            {
                _logger.LogDebug("Circuit open for webhook {SubscriptionId}; deferring", subscription.Id);
                continue;
            }

            var limit = await _rateLimiter
                .AcquireAsync("webhook", subscription.Id.ToString(), subscription.RateLimitPerMinute, TimeSpan.FromMinutes(1), cancellationToken)
                .ConfigureAwait(false);

            if (!limit.IsAllowed)
            {
                continue;
            }

            await AttemptAsync(subscription, delivery, cancellationToken).ConfigureAwait(false);
            _subscriptions.Update(subscription);
            processed++;
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return processed;
    }

    private async Task AttemptAsync(
        Domain.Entities.Integration.WebhookSubscription subscription,
        Domain.Entities.Integration.WebhookDelivery delivery,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var client = _httpClientFactory.CreateClient("webhooks");

        try
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var secret = _protector.Unprotect(subscription.SecretCipher);

            using var request = new HttpRequestMessage(HttpMethod.Post, subscription.Url)
            {
                Content = new StringContent(delivery.Payload, Encoding.UTF8, "application/json")
            };

            request.Headers.TryAddWithoutValidation(HttpHeaders.WebhookEvent, delivery.EventType);
            request.Headers.TryAddWithoutValidation(HttpHeaders.WebhookTimestamp, timestamp.ToString());
            request.Headers.TryAddWithoutValidation(HttpHeaders.WebhookSignature, ComputeSignature(secret, delivery.Payload, timestamp));

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                delivery.RecordSuccess((int)response.StatusCode, body.Truncate(MaxResponseBodyChars), stopwatch.ElapsedMilliseconds);
                subscription.RecordDeliverySuccess();

                _logger.LogDebug(
                    "Delivered {EventType} to {SubscriptionId} in {DurationMs}ms",
                    delivery.EventType, subscription.Id, stopwatch.ElapsedMilliseconds);
                return;
            }

            delivery.RecordFailure(
                (int)response.StatusCode,
                $"{(int)response.StatusCode} {response.ReasonPhrase}: {body.Truncate(500)}",
                stopwatch.ElapsedMilliseconds,
                subscription.MaxRetries);

            subscription.RecordDeliveryFailure();

            _logger.LogWarning(
                "Webhook {SubscriptionId} returned {StatusCode} for {EventType} (attempt {Attempt})",
                subscription.Id, (int)response.StatusCode, delivery.EventType, delivery.AttemptCount);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            stopwatch.Stop();
            delivery.RecordFailure(null, ex.Message, stopwatch.ElapsedMilliseconds, subscription.MaxRetries);
            subscription.RecordDeliveryFailure();

            _logger.LogWarning(ex, "Webhook {SubscriptionId} delivery failed", subscription.Id);
        }
    }

    /// <summary>
    /// HMAC-SHA256 over <c>{timestamp}.{payload}</c>. The timestamp is inside
    /// the signed material so a captured request cannot be replayed later with a
    /// fresh timestamp header.
    /// </summary>
    public string ComputeSignature(string secret, string payload, long timestamp)
    {
        var material = Encoding.UTF8.GetBytes($"{timestamp}.{payload}");
        var key = Encoding.UTF8.GetBytes(secret);

        return "sha256=" + Convert.ToHexString(HMACSHA256.HashData(key, material)).ToLowerInvariant();
    }

    /// <summary>
    /// Evaluates a subscription's optional filter against the payload.
    /// Supported form: <c>path=value</c> pairs joined by <c>&amp;</c>, where
    /// <c>path</c> is a dotted JSON path into the event body.
    /// </summary>
    internal static bool MatchesFilter(string? filter, string payload)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);

            foreach (var clause in filter.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = clause.IndexOf('=');

                if (separator <= 0)
                {
                    continue;
                }

                var path = clause[..separator].Trim();
                var expected = clause[(separator + 1)..].Trim();

                if (!TryResolve(document.RootElement, path, out var actual) ||
                    !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryResolve(JsonElement root, string path, out string? value)
    {
        value = null;
        var current = root;

        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return false;
            }
        }

        value = current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => current.GetRawText(),
            _ => null
        };

        return value is not null;
    }
}
