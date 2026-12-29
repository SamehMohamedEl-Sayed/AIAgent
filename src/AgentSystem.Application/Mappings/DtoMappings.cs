using AgentSystem.Application.Agents;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Integration;

namespace AgentSystem.Application.Mappings;

/// <summary>
/// Entity-to-DTO mappings. Enums are projected as strings so the API contract
/// does not break when an enum's numeric value shifts, and value objects are
/// flattened into primitives.
///
/// These are plain methods so a renamed or removed property is a compile error
/// rather than a value that is silently missing at run time.
/// </summary>
public static class DtoMappings
{
    public static AgentDto ToDto(this Agent agent) => new()
    {
        Id = agent.Id,
        TenantId = agent.TenantId,
        Name = agent.Name,
        Description = agent.Description,
        Type = agent.Type.ToString(),
        State = agent.State.ToString(),
        IsEnabled = agent.IsEnabled,
        ProviderKey = agent.Configuration.ProviderKey,
        Model = agent.Configuration.Model,
        Temperature = agent.Configuration.Temperature,
        MaxTokens = agent.Configuration.MaxTokens,
        StreamingEnabled = agent.Configuration.StreamingEnabled,
        MemoryEnabled = agent.Configuration.MemoryEnabled,
        SystemPrompt = agent.Configuration.SystemPrompt,
        TotalExecutions = agent.TotalExecutions,
        FailedExecutions = agent.FailedExecutions,
        SuccessRate = agent.SuccessRate,
        LastExecutedAt = agent.LastExecutedAt,
        CreatedAt = agent.CreatedAt,
        Capabilities = [.. agent.Capabilities.Select(ToDto)],
        RequiredPermissions = [.. agent.RequiredPermissions]
    };

    public static AgentCapabilityDto ToDto(this AgentCapability capability) => new()
    {
        Name = capability.Name,
        Description = capability.Description,
        InputSchema = capability.InputSchema,
        OutputSchema = capability.OutputSchema,
        IsEnabled = capability.IsEnabled,
        RequiredPermissions = [.. capability.RequiredPermissions]
    };

    public static AgentSummaryDto ToSummaryDto(this Agent agent) => new(
        agent.Id,
        agent.Name,
        agent.Type.ToString(),
        agent.State.ToString(),
        agent.IsEnabled,
        agent.SuccessRate);

    public static AgentExecutionDto ToDto(this AgentExecution execution) => new()
    {
        Id = execution.Id,
        AgentId = execution.AgentId,
        Capability = execution.Capability,
        Status = execution.Status.ToString(),
        Output = execution.Output,
        ErrorCode = execution.ErrorCode,
        ErrorMessage = execution.ErrorMessage,
        StartedAt = execution.StartedAt,
        FinishedAt = execution.FinishedAt,
        DurationMs = execution.DurationMs,
        PromptTokens = execution.PromptTokens,
        CompletionTokens = execution.CompletionTokens,
        EstimatedCost = execution.EstimatedCost,
        ProviderKey = execution.ProviderKey,
        Model = execution.Model,
        ServedFromCache = execution.ServedFromCache,
        CorrelationId = execution.CorrelationId
    };

    public static ExecutionResultDto ToDto(this AgentExecutionResult result) => new()
    {
        Succeeded = result.Succeeded,
        Output = result.Output,
        Data = result.DataJson,
        ErrorCode = result.ErrorCode,
        ErrorMessage = result.ErrorMessage,
        PromptTokens = result.Usage.PromptTokens,
        CompletionTokens = result.Usage.CompletionTokens,
        EstimatedCost = result.EstimatedCost,
        DurationMs = result.DurationMs,
        ProviderKey = result.ProviderKey,
        Model = result.Model,
        FromCache = result.FromCache,
        Queued = result.Queued,
        ExecutionId = result.ExecutionId,
        Citations = result.Citations ?? []
    };

    public static ConversationDto ToDto(this Conversation conversation) => new()
    {
        Id = conversation.Id,
        AgentId = conversation.AgentId,
        UserId = conversation.UserId,
        Title = conversation.Title,
        Status = conversation.Status.ToString(),
        LastSentiment = conversation.LastSentiment?.ToString(),
        TotalTokens = conversation.TotalTokens,
        LastMessageAt = conversation.LastMessageAt,
        CreatedAt = conversation.CreatedAt,
        Messages = [.. conversation.Messages.Select(ToDto)]
    };

    public static MessageDto ToDto(this Message message) => new(
        message.Id,
        message.Sequence,
        message.Role.ToString(),
        message.Content,
        message.TokenCount,
        message.CreatedAt)
    {
        ToolName = message.ToolName
    };

    public static DocumentDto ToDto(this Document document) => new()
    {
        Id = document.Id,
        FileName = document.FileName,
        ContentType = document.ContentType,
        SizeInBytes = document.SizeInBytes,
        Status = document.Status.ToString(),
        Version = document.Version,
        ChunkCount = document.Chunks.Count,
        Tags = [.. document.Tags],
        CreatedAt = document.CreatedAt
    };

    public static RoleDto ToDto(this Role role) => new(
        role.Id,
        role.Name,
        role.Description,
        role.IsSystemRole,
        role.ParentRoleName,
        [.. role.Permissions]);

    /// <summary>Never exposes the signing secret, which stays encrypted on the entity.</summary>
    public static WebhookSubscriptionDto ToDto(this WebhookSubscription subscription) => new()
    {
        Id = subscription.Id,
        Name = subscription.Name,
        Url = subscription.Url,
        IsActive = subscription.IsActive,
        IsCircuitOpen = subscription.IsCircuitOpen,
        EventTypes = [.. subscription.EventTypes],
        Filter = subscription.Filter,
        MaxRetries = subscription.MaxRetries,
        ConsecutiveFailures = subscription.ConsecutiveFailures,
        LastDeliveryAt = subscription.LastDeliveryAt
    };
}
