using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;

namespace AgentSystem.Domain.Events;

// ---------------------------------------------------------------------------
// Agent lifecycle
// ---------------------------------------------------------------------------

public sealed record AgentCreatedEvent(Guid AgentId, Guid TenantId, string Name, AgentType Type) : DomainEventBase;

public sealed record AgentUpdatedEvent(Guid AgentId, Guid TenantId, string[] ChangedFields) : DomainEventBase;

public sealed record AgentStateChangedEvent(Guid AgentId, AgentState From, AgentState To) : DomainEventBase;

public sealed record AgentDeletedEvent(Guid AgentId, Guid TenantId) : DomainEventBase;

public sealed record AgentExecutedEvent(
    Guid AgentId,
    Guid ExecutionId,
    string Capability,
    long DurationMs,
    int PromptTokens,
    int CompletionTokens,
    decimal EstimatedCost) : DomainEventBase;

public sealed record AgentFailedEvent(
    Guid AgentId,
    Guid ExecutionId,
    string Capability,
    string ErrorCode,
    string ErrorMessage) : DomainEventBase;

// ---------------------------------------------------------------------------
// Conversations and documents
// ---------------------------------------------------------------------------

public sealed record ConversationStartedEvent(Guid ConversationId, Guid AgentId, Guid? UserId) : DomainEventBase;

public sealed record MessageAppendedEvent(Guid ConversationId, Guid MessageId, MessageRole Role, int TokenCount) : DomainEventBase;

public sealed record ConversationEscalatedEvent(Guid ConversationId, string Reason, Guid? AssignedTo) : DomainEventBase;

public sealed record ConversationClosedEvent(Guid ConversationId, ConversationStatus FinalStatus) : DomainEventBase;

public sealed record DocumentIngestedEvent(Guid DocumentId, Guid TenantId, string FileName, int ChunkCount) : DomainEventBase;

public sealed record DocumentIndexingFailedEvent(Guid DocumentId, string Reason) : DomainEventBase;

// ---------------------------------------------------------------------------
// Security and identity
// ---------------------------------------------------------------------------

public sealed record UserRegisteredEvent(Guid UserId, Guid TenantId, string Email) : DomainEventBase;

public sealed record PermissionChangedEvent(Guid SubjectId, string SubjectKind, string[] Added, string[] Removed) : DomainEventBase;

public sealed record ApiKeyIssuedEvent(Guid ApiKeyId, Guid TenantId, string Name, DateTimeOffset? ExpiresAt) : DomainEventBase;

public sealed record ApiKeyRevokedEvent(Guid ApiKeyId, string Reason) : DomainEventBase;

public sealed record UserActivityEvent(Guid UserId, string Action, string? Resource) : DomainEventBase;

// ---------------------------------------------------------------------------
// Wakala (contract management)
// ---------------------------------------------------------------------------

public sealed record WakalaContractCreatedEvent(Guid ContractId, Guid TenantId, string Reference, decimal Principal, string Currency) : DomainEventBase;

public sealed record WakalaContractStatusChangedEvent(Guid ContractId, WakalaContractStatus From, WakalaContractStatus To, string? Reason) : DomainEventBase;

public sealed record WakalaTransactionRecordedEvent(Guid ContractId, Guid TransactionId, WakalaTransactionType Type, decimal Amount) : DomainEventBase;

public sealed record WakalaReportGeneratedEvent(Guid ContractId, string ReportKind, string StorageKey) : DomainEventBase;

// ---------------------------------------------------------------------------
// Support
// ---------------------------------------------------------------------------

public sealed record SupportTicketCreatedEvent(Guid TicketId, Guid TenantId, TicketPriority Priority, string Subject) : DomainEventBase;

public sealed record SupportTicketStatusChangedEvent(Guid TicketId, TicketStatus From, TicketStatus To) : DomainEventBase;

public sealed record SupportTicketEscalatedEvent(Guid TicketId, string Reason, Guid? AssignedTo) : DomainEventBase;

// ---------------------------------------------------------------------------
// Integration / system
// ---------------------------------------------------------------------------

public sealed record DataChangedEvent(string EntityName, Guid EntityId, string Operation, Guid? TenantId) : DomainEventBase;

public sealed record WebhookSubscriptionChangedEvent(Guid SubscriptionId, string Operation) : DomainEventBase;

public sealed record SystemAlertEvent(string Severity, string Component, string Message) : DomainEventBase;

public sealed record ConnectivityChangedEvent(ConnectivityState From, ConnectivityState To, string? Provider) : DomainEventBase;
