using System.Text.Json;
using AgentSystem.API.Authentication;
using AgentSystem.Application.Agents;
using AgentSystem.Application.DTOs;
using AgentSystem.Application.UseCases.Agents;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;
using AgentSystem.SharedKernel.Paging;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Perm = AgentSystem.SharedKernel.Constants.Permissions;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Agent definition, lifecycle and execution.
///
/// The two execution endpoints differ in shape, not capability: <c>execute</c>
/// buffers the whole result, while <c>stream</c> emits server-sent events for
/// interactive use.
/// </summary>
[ApiVersion("1.0")]
public sealed class AgentsController : ApiControllerBase
{
    /// <summary>Lists the agents in the caller's tenant.</summary>
    [HttpGet]
    [RequiresPermission(Perm.ViewAgent)]
    [ProducesResponseType(typeof(PagedResult<AgentSummaryDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] AgentType? type,
        [FromQuery] bool onlyEnabled = false,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = PageRequest.DefaultPageSize,
        CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new ListAgentsQuery
        {
            Type = type,
            OnlyEnabled = onlyEnabled,
            Search = search,
            Page = page,
            PageSize = pageSize
        }, cancellationToken));

    /// <summary>Returns one agent with its stored capabilities.</summary>
    [HttpGet("{agentId:guid}")]
    [RequiresPermission(Perm.ViewAgent)]
    [ProducesResponseType(typeof(AgentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid agentId, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new GetAgentQuery(agentId), cancellationToken));

    /// <summary>
    /// Returns the capabilities the runtime actually exposes, which for a
    /// configuration-driven agent may exceed what is stored.
    /// </summary>
    [HttpGet("{agentId:guid}/capabilities")]
    [RequiresPermission(Perm.ViewAgent)]
    [ProducesResponseType(typeof(IReadOnlyList<AgentCapabilityDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Capabilities(Guid agentId, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new GetAgentCapabilitiesQuery(agentId), cancellationToken));

    /// <summary>Recent execution records for the agent, newest first.</summary>
    [HttpGet("{agentId:guid}/executions")]
    [RequiresPermission(Perm.ViewAgent)]
    [ProducesResponseType(typeof(IReadOnlyList<AgentExecutionDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Executions(Guid agentId, [FromQuery] int take = 50, CancellationToken cancellationToken = default)
        => FromResult(await Mediator.Send(new GetAgentExecutionsQuery(agentId, take), cancellationToken));

    /// <summary>Creates an agent.</summary>
    [HttpPost]
    [RequiresPermission(Perm.CreateAgent)]
    [ProducesResponseType(typeof(AgentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] CreateAgentCommand command, CancellationToken cancellationToken)
        => CreatedFromResult(await Mediator.Send(command, cancellationToken), nameof(Get), dto => new { agentId = dto.Id, version = "1.0" });

    /// <summary>Updates an agent's definition or tuning.</summary>
    [HttpPut("{agentId:guid}")]
    [RequiresPermission(Perm.UpdateAgent)]
    [ProducesResponseType(typeof(AgentDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(Guid agentId, [FromBody] UpdateAgentCommand command, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(command with { AgentId = agentId }, cancellationToken));

    /// <summary>Soft-deletes an agent; its execution history is retained.</summary>
    [HttpDelete("{agentId:guid}")]
    [RequiresPermission(Perm.DeleteAgent)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid agentId, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new DeleteAgentCommand(agentId), cancellationToken));

    /// <summary>Executes one capability and returns the complete result.</summary>
    [HttpPost("{agentId:guid}/execute")]
    [RequiresPermission(Perm.ExecuteAgent)]
    [ProducesResponseType(typeof(ExecutionResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Execute(Guid agentId, [FromBody] ExecuteAgentRequest request, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ExecuteAgentCommand
        {
            AgentId = agentId,
            Capability = request.Capability,
            ArgumentsJson = request.Arguments?.GetRawText() ?? "{}",
            Prompt = request.Prompt,
            ConversationId = request.ConversationId,
            BypassCache = request.BypassCache,
            TimeoutSecondsOverride = request.TimeoutSeconds
        }, cancellationToken));

    /// <summary>Runs the same capability over many argument sets.</summary>
    [HttpPost("{agentId:guid}/execute/batch")]
    [RequiresPermission(Perm.ExecuteAgent)]
    [ProducesResponseType(typeof(IReadOnlyList<ExecutionResultDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> ExecuteBatch(Guid agentId, [FromBody] ExecuteBatchRequest request, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ExecuteAgentBatchCommand
        {
            AgentId = agentId,
            Capability = request.Capability,
            ArgumentSets = [.. request.ArgumentSets.Select(a => a.GetRawText())],
            MaxDegreeOfParallelism = request.MaxDegreeOfParallelism
        }, cancellationToken));

    /// <summary>
    /// Streams the answer as server-sent events. Each frame is a JSON chunk;
    /// the final frame carries the aggregated token usage.
    /// </summary>
    [HttpPost("{agentId:guid}/stream")]
    [RequiresPermission(Perm.ExecuteAgent)]
    [Produces("text/event-stream")]
    public async Task Stream(
        Guid agentId,
        [FromBody] ExecuteAgentRequest request,
        [FromServices] IAgentRuntime runtime,
        CancellationToken cancellationToken)
    {
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";

        var executionRequest = new AgentExecutionRequest
        {
            AgentId = agentId,
            Capability = request.Capability,
            ArgumentsJson = request.Arguments?.GetRawText() ?? "{}",
            Prompt = request.Prompt,
            ConversationId = request.ConversationId,
            Stream = true
        };

        await foreach (var chunk in runtime.StreamAsync(executionRequest, cancellationToken).ConfigureAwait(false))
        {
            await Response.WriteAsync($"data: {chunk.ToJson()}\n\n", cancellationToken).ConfigureAwait(false);

            // Without an explicit flush the chunks buffer and the caller sees
            // nothing until the response completes, defeating streaming.
            await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        await Response.WriteAsync("data: [DONE]\n\n", cancellationToken).ConfigureAwait(false);
        await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Drives the agent through its lifecycle state machine.</summary>
    [HttpPost("{agentId:guid}/lifecycle/{action}")]
    [RequiresPermission(Perm.ManageAgentLifecycle)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Lifecycle(Guid agentId, LifecycleAction action, CancellationToken cancellationToken)
        => FromResult(await Mediator.Send(new ChangeAgentLifecycleCommand(agentId, action), cancellationToken));
}

/// <summary>Body of an execute request. <c>arguments</c> is free-form JSON matching the capability schema.</summary>
public sealed record ExecuteAgentRequest
{
    public required string Capability { get; init; }
    public JsonElement? Arguments { get; init; }
    public string? Prompt { get; init; }
    public Guid? ConversationId { get; init; }
    public bool BypassCache { get; init; }
    public int? TimeoutSeconds { get; init; }
}

public sealed record ExecuteBatchRequest
{
    public required string Capability { get; init; }
    public required IReadOnlyList<JsonElement> ArgumentSets { get; init; }
    public int MaxDegreeOfParallelism { get; init; } = 4;
}
