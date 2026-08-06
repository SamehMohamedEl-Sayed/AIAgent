namespace AgentSystem.Domain.Enums;

/// <summary>
/// Discriminator used by the agent factory to resolve a concrete
/// <c>BaseAgent</c> implementation. Add a member here, then register the CLR
/// type against it - see the customisation guide, "Adding a new agent type".
/// </summary>
public enum AgentType
{
    Custom = 0,
    Wakala = 1,
    CustomerService = 2,
    DataAnalysis = 3,
    ReportGeneration = 4,
    WorkflowAutomation = 5
}

/// <summary>
/// Lifecycle state. Legal transitions are enforced by
/// <c>AgentLifecycleManager</c>; the entity itself only records the value.
/// </summary>
public enum AgentState
{
    Idle = 0,
    Initializing = 1,
    Ready = 2,
    Processing = 3,
    Paused = 4,
    Completed = 5,
    Failed = 6,
    Error = 7,
    Stopped = 8,
    Destroyed = 9
}

public enum ExecutionStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4,
    TimedOut = 5,
    Queued = 6
}

public enum MessageRole
{
    System = 0,
    User = 1,
    Assistant = 2,
    Tool = 3,
    Function = 4
}

public enum AiProviderKind
{
    Ollama = 0,
    OpenAI = 1,
    Claude = 2,
    Custom = 3
}

public enum ConversationStatus
{
    Active = 0,
    Idle = 1,
    Escalated = 2,
    Closed = 3,
    Archived = 4
}

public enum DocumentStatus
{
    Pending = 0,
    Processing = 1,
    Indexed = 2,
    Failed = 3
}

public enum WakalaContractStatus
{
    Draft = 0,
    UnderReview = 1,
    Approved = 2,
    Active = 3,
    Suspended = 4,
    Matured = 5,
    Terminated = 6,
    Rejected = 7
}

public enum WakalaTransactionType
{
    Deposit = 0,
    Withdrawal = 1,
    ProfitDistribution = 2,
    FeeCharge = 3,
    Adjustment = 4
}

public enum TicketStatus
{
    New = 0,
    Open = 1,
    Pending = 2,
    Escalated = 3,
    Resolved = 4,
    Closed = 5
}

public enum TicketPriority
{
    Low = 0,
    Normal = 1,
    High = 2,
    Urgent = 3
}

public enum Sentiment
{
    VeryNegative = -2,
    Negative = -1,
    Neutral = 0,
    Positive = 1,
    VeryPositive = 2
}

public enum QueuedRequestStatus
{
    Pending = 0,
    Processing = 1,
    Completed = 2,
    Failed = 3,
    DeadLettered = 4
}

public enum RequestPriority
{
    Low = 0,
    Normal = 1,
    High = 2,
    Critical = 3
}

public enum WebhookDeliveryStatus
{
    Pending = 0,
    Delivered = 1,
    Failed = 2,
    Abandoned = 3
}

public enum ConnectivityState
{
    Online = 0,
    Degraded = 1,
    Offline = 2
}

/// <summary>Effect of an ABAC policy rule when its condition matches.</summary>
public enum PolicyEffect
{
    Deny = 0,
    Allow = 1
}
