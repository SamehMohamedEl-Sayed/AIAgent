using AgentSystem.Application.Agents;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AgentSystem.API.Hubs;

/// <summary>
/// WebSocket surface for interactive agent use.
///
/// Compared with the SSE endpoint on <c>AgentsController</c>, the hub adds
/// bidirectional messaging and server-initiated pushes (execution progress,
/// escalation notices), which a one-way SSE stream cannot provide.
/// </summary>
[Authorize]
public sealed class AgentStreamHub : Hub
{
    private readonly IAgentRuntime _runtime;
    private readonly ICurrentUser _currentUser;
    private readonly ILogger<AgentStreamHub> _logger;

    public AgentStreamHub(IAgentRuntime runtime, ICurrentUser currentUser, ILogger<AgentStreamHub> logger)
    {
        _runtime = runtime;
        _currentUser = currentUser;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        // Every connection joins its tenant's group, so a broadcast can never
        // cross a tenant boundary.
        if (_currentUser.TenantId is { } tenantId)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, TenantGroup(tenantId)).ConfigureAwait(false);
        }

        _logger.LogDebug("Hub connection {ConnectionId} opened for user {UserId}", Context.ConnectionId, _currentUser.UserId);

        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (_currentUser.TenantId is { } tenantId)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, TenantGroup(tenantId)).ConfigureAwait(false);
        }

        if (exception is not null)
        {
            _logger.LogWarning(exception, "Hub connection {ConnectionId} dropped", Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams an agent's answer to the calling client. Returns an
    /// <see cref="IAsyncEnumerable{T}"/>, which SignalR turns into a client-side
    /// stream with backpressure handled by the transport.
    /// </summary>
    public async IAsyncEnumerable<StreamChunk> StreamAgent(
        Guid agentId,
        string prompt,
        Guid? conversationId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!_currentUser.HasPermission(Permissions.ExecuteAgent))
        {
            yield return StreamChunk.Failed("permission.denied", "The permission 'agent.execute' is required.");
            yield break;
        }

        var request = new AgentExecutionRequest
        {
            AgentId = agentId,
            Capability = "ChatContinuation",
            Prompt = prompt,
            ConversationId = conversationId,
            Stream = true
        };

        await foreach (var response in _runtime.StreamAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return response.IsSuccess
                ? new StreamChunk(response.Content, response.IsPartial, response.Usage.TotalTokens, null, null)
                : StreamChunk.Failed(response.ErrorCode!, response.ErrorMessage!);
        }
    }

    /// <summary>Subscribes the caller to progress notifications for one agent.</summary>
    public Task WatchAgent(Guid agentId) => Groups.AddToGroupAsync(Context.ConnectionId, AgentGroup(agentId));

    public Task UnwatchAgent(Guid agentId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, AgentGroup(agentId));

    internal static string TenantGroup(Guid tenantId) => $"tenant:{tenantId}";

    internal static string AgentGroup(Guid agentId) => $"agent:{agentId}";
}

/// <summary>One frame of a hub stream.</summary>
public sealed record StreamChunk(string Content, bool IsPartial, int TotalTokens, string? ErrorCode, string? ErrorMessage)
{
    public bool IsSuccess => ErrorCode is null;

    public static StreamChunk Failed(string errorCode, string errorMessage)
        => new(string.Empty, false, 0, errorCode, errorMessage);
}

/// <summary>
/// Pushes server-initiated notifications to hub clients. Injected wherever a
/// background worker needs to reach connected users.
/// </summary>
public sealed class AgentNotifier
{
    private readonly IHubContext<AgentStreamHub> _hub;

    public AgentNotifier(IHubContext<AgentStreamHub> hub) => _hub = hub;

    public Task NotifyTenantAsync(Guid tenantId, string eventName, object payload, CancellationToken cancellationToken = default)
        => _hub.Clients.Group(AgentStreamHub.TenantGroup(tenantId)).SendAsync(eventName, payload, cancellationToken);

    public Task NotifyAgentWatchersAsync(Guid agentId, string eventName, object payload, CancellationToken cancellationToken = default)
        => _hub.Clients.Group(AgentStreamHub.AgentGroup(agentId)).SendAsync(eventName, payload, cancellationToken);
}
