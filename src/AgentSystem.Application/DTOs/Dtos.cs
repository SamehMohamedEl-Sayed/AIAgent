using AgentSystem.Domain.Enums;

namespace AgentSystem.Application.DTOs;

public sealed record AgentDto
{
    public Guid Id { get; init; }
    public Guid TenantId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string Type { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public bool IsEnabled { get; init; }
    public string ProviderKey { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public double Temperature { get; init; }
    public int MaxTokens { get; init; }
    public bool StreamingEnabled { get; init; }
    public bool MemoryEnabled { get; init; }
    public string? SystemPrompt { get; init; }
    public long TotalExecutions { get; init; }
    public long FailedExecutions { get; init; }
    public double SuccessRate { get; init; }
    public DateTimeOffset? LastExecutedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public IReadOnlyList<AgentCapabilityDto> Capabilities { get; init; } = [];
    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];
}

public sealed record AgentCapabilityDto
{
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string InputSchema { get; init; } = "{}";
    public string? OutputSchema { get; init; }
    public bool IsEnabled { get; init; }
    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];
}

public sealed record AgentSummaryDto(Guid Id, string Name, string Type, string State, bool IsEnabled, double SuccessRate);

public sealed record AgentExecutionDto
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public string Capability { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? Output { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public long? DurationMs { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public decimal EstimatedCost { get; init; }
    public string? ProviderKey { get; init; }
    public string? Model { get; init; }
    public bool ServedFromCache { get; init; }
    public string CorrelationId { get; init; } = string.Empty;
}

public sealed record ExecutionResultDto
{
    public bool Succeeded { get; init; }
    public string? Output { get; init; }
    public string? Data { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public decimal EstimatedCost { get; init; }
    public long DurationMs { get; init; }
    public string? ProviderKey { get; init; }
    public string? Model { get; init; }
    public bool FromCache { get; init; }
    public bool Queued { get; init; }
    public Guid? ExecutionId { get; init; }
    public IReadOnlyList<string>? Citations { get; init; }
}

public sealed record ConversationDto
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public Guid? UserId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? LastSentiment { get; init; }
    public int TotalTokens { get; init; }
    public DateTimeOffset? LastMessageAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public IReadOnlyList<MessageDto> Messages { get; init; } = [];
}

public sealed record MessageDto(Guid Id, int Sequence, string Role, string Content, int TokenCount, DateTimeOffset CreatedAt)
{
    public string? ToolName { get; init; }
}

public sealed record DocumentDto
{
    public Guid Id { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public long SizeInBytes { get; init; }
    public string Status { get; init; } = string.Empty;
    public int Version { get; init; }
    public int ChunkCount { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record SearchResultDto(Guid ChunkId, Guid? DocumentId, string Excerpt, double Score, string? Section);

public sealed record WakalaContractDto
{
    public Guid Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string PrincipalName { get; init; } = string.Empty;
    public string AgentName { get; init; } = string.Empty;
    public decimal Principal { get; init; }
    public string Currency { get; init; } = string.Empty;
    public decimal ExpectedProfitRate { get; init; }
    public decimal AgencyFeeRate { get; init; }
    public DateOnly StartDate { get; init; }
    public DateOnly MaturityDate { get; init; }
    public string Status { get; init; } = string.Empty;
    public decimal InvestedBalance { get; init; }
    public decimal RealisedProfit { get; init; }
    public int TenorInDays { get; init; }
    public IReadOnlyList<WakalaTermDto> Terms { get; init; } = [];
    public IReadOnlyList<WakalaTransactionDto> Transactions { get; init; } = [];
}

public sealed record WakalaTermDto(string Code, string Text, bool IsMandatory, string? ValidationRule);

public sealed record WakalaTransactionDto(Guid Id, string Type, decimal Amount, string Currency, DateOnly ValueDate, string? Note);

public sealed record SupportTicketDto
{
    public Guid Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string CustomerName { get; init; } = string.Empty;
    public string Subject { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Priority { get; init; } = string.Empty;
    public string? Sentiment { get; init; }
    public Guid? AssignedTo { get; init; }
    public DateTimeOffset? SlaDueAt { get; init; }
    public bool IsBreachingSla { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    public string? Resolution { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record UserDto
{
    public Guid Id { get; init; }
    public Guid TenantId { get; init; }
    public string Email { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool IsActive { get; init; }
    public bool EmailConfirmed { get; init; }
    public bool MfaEnabled { get; init; }
    public bool IsLockedOut { get; init; }
    public DateTimeOffset? LastLoginAt { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];
    public IReadOnlyList<string> Permissions { get; init; } = [];
}

public sealed record RoleDto(Guid Id, string Name, string? Description, bool IsSystemRole, string? ParentRoleName, IReadOnlyList<string> Permissions);

public sealed record WebhookSubscriptionDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public bool IsActive { get; init; }
    public bool IsCircuitOpen { get; init; }
    public IReadOnlyList<string> EventTypes { get; init; } = [];
    public string? Filter { get; init; }
    public int MaxRetries { get; init; }
    public int ConsecutiveFailures { get; init; }
    public DateTimeOffset? LastDeliveryAt { get; init; }
}

public sealed record ProviderStatusDto(string ProviderKey, string Kind, bool IsAvailable, bool SupportsOffline, long LatencyMs, string? Detail);

public sealed record ModelDto(string Id, string? DisplayName, string Provider, int ContextWindow, bool SupportsFunctions, bool SupportsEmbeddings, bool IsLocal);

public sealed record SystemStatusDto
{
    public string ConnectivityState { get; init; } = nameof(Domain.Enums.ConnectivityState.Online);
    public IReadOnlyList<ProviderStatusDto> Providers { get; init; } = [];
    public int QueuePending { get; init; }
    public int QueueDeadLettered { get; init; }
    public int RegisteredAgents { get; init; }
    public IReadOnlyList<string> PipelineStages { get; init; } = [];
    public string Version { get; init; } = "1.0.0";
}

public sealed record TokenResponseDto(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt, string TokenType = "Bearer");

public sealed record AuditEntryDto(string Operation, string? ChangedColumns, string? UserName, string? IpAddress, string? CorrelationId, DateTimeOffset OccurredAt);
