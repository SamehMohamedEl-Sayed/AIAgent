using AgentSystem.API.Authentication;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.DTOs;
using AgentSystem.Application.UseCases.System;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Operational surface: connectivity, provider catalogue, the offline queue and
/// the shape of the execution pipeline.
/// </summary>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/system")]
public sealed class SystemController : ApiControllerBase
{
    /// <summary>
    /// Aggregate status: connectivity state, per-provider reachability, queue
    /// depth, registered agents and the ordered pipeline stages.
    /// </summary>
    [HttpGet("status")]
    [Authorize]
    [ProducesResponseType(typeof(SystemStatusDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new GetSystemStatusQuery(), cancellationToken));

    /// <summary>Models available from one provider, or from all of them.</summary>
    [HttpGet("models")]
    [Authorize]
    [ProducesResponseType(typeof(IReadOnlyList<ModelDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Models([FromQuery] string? provider, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ListModelsQuery(provider), cancellationToken));

    /// <summary>Forces an immediate connectivity probe rather than waiting for the background poll.</summary>
    [HttpPost("connectivity/probe")]
    [RequiresPermission(Perm.ConfigureSystem)]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    public async Task<IActionResult> Probe(CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ProbeConnectivityCommand(), cancellationToken));

    /// <summary>Counts of pending, processing, failed and dead-lettered queue items.</summary>
    [HttpGet("queue")]
    [RequiresPermission(Perm.ViewTelemetry)]
    [ProducesResponseType(typeof(QueueStatistics), StatusCodes.Status200OK)]
    public async Task<IActionResult> Queue(CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new GetQueueStatisticsQuery(), cancellationToken));

    /// <summary>Returns dead-lettered AI requests to the pending queue.</summary>
    [HttpPost("queue/replay")]
    [RequiresPermission(Perm.ConfigureSystem)]
    [ProducesResponseType(typeof(int), StatusCodes.Status200OK)]
    public async Task<IActionResult> ReplayDeadLetter([FromQuery] int maxItems = 100, CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new ReplayDeadLetterCommand(maxItems), cancellationToken));
}
