using AgentSystem.API.Authentication;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Abstractions;
using Asp.Versioning;
using AutoMapper;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Webhook subscription management.
///
/// Receivers verify delivery authenticity with the HMAC-SHA256 signature in
/// <c>X-AgentSystem-Signature</c>, computed over
/// <c>{timestamp}.{payload}</c> with the shared secret. The secret is shown
/// once at creation and stored encrypted thereafter.
/// </summary>
[ApiVersion("1.0")]
public sealed class WebhooksController : ApiControllerBase
{
    private readonly IWebhookSubscriptionRepository _subscriptions;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ISecretProtector _protector;
    private readonly ICurrentUser _currentUser;
    private readonly IMapper _mapper;

    public WebhooksController(
        IWebhookSubscriptionRepository subscriptions,
        IUnitOfWork unitOfWork,
        ISecretProtector protector,
        ICurrentUser currentUser,
        IMapper mapper)
    {
        _subscriptions = subscriptions;
        _unitOfWork = unitOfWork;
        _protector = protector;
        _currentUser = currentUser;
        _mapper = mapper;
    }

    /// <summary>Lists the tenant's webhook subscriptions.</summary>
    [HttpGet]
    [RequiresPermission(Perm.ManageWebhooks)]
    [ProducesResponseType(typeof(IReadOnlyList<WebhookSubscriptionDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var items = await _subscriptions.ListAllAsync(cancellationToken).ConfigureAwait(false);
        return Ok(items.Select(_mapper.Map<WebhookSubscriptionDto>));
    }

    /// <summary>
    /// Registers an endpoint. The generated signing secret is returned once and
    /// is not retrievable afterwards - rotate it if it is lost.
    /// </summary>
    [HttpPost]
    [RequiresPermission(Perm.ManageWebhooks)]
    [ProducesResponseType(typeof(CreateWebhookResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create([FromBody] CreateWebhookRequest request, CancellationToken cancellationToken)
    {
        if (_currentUser.TenantId is not { } tenantId)
        {
            return BadRequest(new ProblemDetails { Status = 400, Title = "The request does not carry a tenant context." });
        }

        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        var subscription = WebhookSubscription.Create(
            tenantId,
            request.Name,
            request.Url,
            _protector.Protect(secret),
            request.EventTypes,
            request.Filter,
            request.MaxRetries,
            request.RateLimitPerMinute);

        await _subscriptions.AddAsync(subscription, cancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Ok(new CreateWebhookResponse(subscription.Id, subscription.Url, secret));
    }

    /// <summary>Updates the endpoint, filter and retry settings.</summary>
    [HttpPut("{subscriptionId:guid}")]
    [RequiresPermission(Perm.ManageWebhooks)]
    [ProducesResponseType(typeof(WebhookSubscriptionDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(Guid subscriptionId, [FromBody] UpdateWebhookRequest request, CancellationToken cancellationToken)
    {
        var subscription = await _subscriptions.GetByIdAsync(subscriptionId, cancellationToken).ConfigureAwait(false);

        if (subscription is null)
        {
            return NotFound();
        }

        subscription.UpdateEndpoint(request.Url, request.Filter, request.MaxRetries, request.RateLimitPerMinute);

        if (request.EventTypes is { Count: > 0 })
        {
            subscription.Subscribe([.. request.EventTypes]);
        }

        if (request.IsActive is { } active)
        {
            subscription.SetActive(active);
        }

        _subscriptions.Update(subscription);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Ok(_mapper.Map<WebhookSubscriptionDto>(subscription));
    }

    /// <summary>Issues a new signing secret, returned once.</summary>
    [HttpPost("{subscriptionId:guid}/rotate-secret")]
    [RequiresPermission(Perm.ManageWebhooks)]
    [ProducesResponseType(typeof(CreateWebhookResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> RotateSecret(Guid subscriptionId, CancellationToken cancellationToken)
    {
        var subscription = await _subscriptions.GetByIdAsync(subscriptionId, cancellationToken).ConfigureAwait(false);

        if (subscription is null)
        {
            return NotFound();
        }

        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        subscription.RotateSecret(_protector.Protect(secret));

        _subscriptions.Update(subscription);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Ok(new CreateWebhookResponse(subscription.Id, subscription.Url, secret));
    }

    /// <summary>Delivery history for a subscription, newest first.</summary>
    [HttpGet("{subscriptionId:guid}/deliveries")]
    [RequiresPermission(Perm.ManageWebhooks)]
    [ProducesResponseType(typeof(IReadOnlyList<WebhookDeliveryDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Deliveries(Guid subscriptionId, [FromQuery] int take = 50, CancellationToken cancellationToken = default)
    {
        var subscription = await _subscriptions.GetByIdAsync(subscriptionId, cancellationToken).ConfigureAwait(false);

        if (subscription is null)
        {
            return NotFound();
        }

        return Ok(subscription.Deliveries
            .OrderByDescending(d => d.CreatedAt)
            .Take(Math.Clamp(take, 1, 500))
            .Select(d => new WebhookDeliveryDto(
                d.Id, d.EventType, d.Status.ToString(), d.AttemptCount,
                d.ResponseStatusCode, d.Error, d.CreatedAt, d.CompletedAt, d.NextAttemptAt, d.DurationMs)));
    }

    /// <summary>Removes a subscription.</summary>
    [HttpDelete("{subscriptionId:guid}")]
    [RequiresPermission(Perm.ManageWebhooks)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid subscriptionId, CancellationToken cancellationToken)
    {
        var subscription = await _subscriptions.GetByIdAsync(subscriptionId, cancellationToken).ConfigureAwait(false);

        if (subscription is null)
        {
            return NotFound();
        }

        _subscriptions.Remove(subscription);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return NoContent();
    }
}

public sealed record CreateWebhookRequest
{
    public required string Name { get; init; }
    public required string Url { get; init; }

    /// <summary>Event names to receive. Use <c>*</c> for everything.</summary>
    public IReadOnlyList<string> EventTypes { get; init; } = ["*"];

    /// <summary>Optional <c>path=value</c> clauses joined by <c>&amp;</c>.</summary>
    public string? Filter { get; init; }

    public int MaxRetries { get; init; } = 5;
    public int RateLimitPerMinute { get; init; } = 120;
}

public sealed record UpdateWebhookRequest
{
    public required string Url { get; init; }
    public IReadOnlyList<string>? EventTypes { get; init; }
    public string? Filter { get; init; }
    public int MaxRetries { get; init; } = 5;
    public int RateLimitPerMinute { get; init; } = 120;
    public bool? IsActive { get; init; }
}

/// <summary>The signing secret appears only in this response.</summary>
public sealed record CreateWebhookResponse(Guid Id, string Url, string Secret);

public sealed record WebhookDeliveryDto(
    Guid Id,
    string EventType,
    string Status,
    int AttemptCount,
    int? ResponseStatusCode,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? NextAttemptAt,
    long? DurationMs);
