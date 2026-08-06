using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;

namespace AgentSystem.Application.Common.Models;

/// <summary>One turn in a chat completion request.</summary>
public sealed record AIMessage(MessageRole Role, string Content)
{
    /// <summary>Set on tool/function results so the provider can correlate the call.</summary>
    public string? ToolCallId { get; init; }

    public string? Name { get; init; }

    public static AIMessage System(string content) => new(MessageRole.System, content);
    public static AIMessage User(string content) => new(MessageRole.User, content);
    public static AIMessage Assistant(string content) => new(MessageRole.Assistant, content);
    public static AIMessage Tool(string toolName, string toolCallId, string content)
        => new(MessageRole.Tool, content) { Name = toolName, ToolCallId = toolCallId };
}

/// <summary>
/// A callable tool advertised to the model. <see cref="ParametersSchema"/> is a
/// JSON Schema object; providers translate it into their own tool format.
/// </summary>
public sealed record AIFunctionDefinition(string Name, string Description, string ParametersSchema)
{
    public static AIFunctionDefinition Create(string name, string description, object parametersSchema)
        => new(name, description, parametersSchema as string ?? parametersSchema.ToJson());
}

/// <summary>A tool invocation the model asked for.</summary>
public sealed record AIToolCall(string Id, string Name, string ArgumentsJson)
{
    public T? DeserializeArguments<T>() => ArgumentsJson.FromJson<T>();

    public JsonElement Arguments => JsonDocument.Parse(string.IsNullOrWhiteSpace(ArgumentsJson) ? "{}" : ArgumentsJson).RootElement;
}

/// <summary>
/// Provider-neutral generation request. Every provider adapter maps this onto
/// its own wire format, so agent code never depends on a vendor SDK.
/// </summary>
public sealed record AIRequest
{
    public required IReadOnlyList<AIMessage> Messages { get; init; }

    /// <summary>Model identifier. When null the provider's configured default is used.</summary>
    public string? Model { get; init; }

    public double Temperature { get; init; } = 0.2d;

    public double TopP { get; init; } = 1.0d;

    public int MaxTokens { get; init; } = 2048;

    public IReadOnlyList<string>? StopSequences { get; init; }

    public IReadOnlyList<AIFunctionDefinition>? Functions { get; init; }

    /// <summary><c>auto</c>, <c>none</c>, or a specific function name.</summary>
    public string? ToolChoice { get; init; }

    /// <summary>Ask the provider for a JSON object rather than free text.</summary>
    public bool JsonMode { get; init; }

    public Guid? TenantId { get; init; }

    public Guid? AgentId { get; init; }

    public string? CorrelationId { get; init; }

    /// <summary>Priority used when the request has to be parked in the offline queue.</summary>
    public RequestPriority Priority { get; init; } = RequestPriority.Normal;

    /// <summary>Opt out of the response cache for this call.</summary>
    public bool BypassCache { get; init; }

    public IReadOnlyDictionary<string, object?>? ProviderOptions { get; init; }

    /// <summary>
    /// Stable fingerprint of everything that affects the answer. Used as the
    /// response-cache key and as an idempotency token in the offline queue.
    /// Deliberately excludes correlation ids and tenant, which do not change output.
    /// </summary>
    public string ComputeCacheKey()
    {
        var parts = new List<string>
        {
            Model ?? "default",
            Temperature.ToString("0.###"),
            TopP.ToString("0.###"),
            MaxTokens.ToString(),
            JsonMode ? "json" : "text",
            ToolChoice ?? "auto"
        };

        parts.AddRange(Messages.Select(m => $"{m.Role}:{m.Content}"));

        if (Functions is not null)
        {
            parts.AddRange(Functions.Select(f => $"fn:{f.Name}:{f.ParametersSchema}"));
        }

        return string.Join('|', parts).ToSha256();
    }
}

public sealed record TokenUsage(int PromptTokens, int CompletionTokens)
{
    public int TotalTokens => PromptTokens + CompletionTokens;

    public static TokenUsage Empty => new(0, 0);

    public static TokenUsage operator +(TokenUsage a, TokenUsage b)
        => new(a.PromptTokens + b.PromptTokens, a.CompletionTokens + b.CompletionTokens);
}

public enum FinishReason
{
    Stop = 0,
    Length = 1,
    ToolCalls = 2,
    ContentFilter = 3,
    Error = 4,
    Cancelled = 5
}

/// <summary>
/// Provider-neutral generation response. During streaming, many partial
/// responses are yielded with <see cref="IsPartial"/> set, followed by one
/// final response carrying the usage totals.
/// </summary>
public sealed record AIResponse
{
    public required string Content { get; init; }

    public string? Model { get; init; }

    public string ProviderKey { get; init; } = string.Empty;

    public TokenUsage Usage { get; init; } = TokenUsage.Empty;

    public FinishReason FinishReason { get; init; } = FinishReason.Stop;

    public IReadOnlyList<AIToolCall>? ToolCalls { get; init; }

    /// <summary>True for streaming deltas; the terminal chunk is false.</summary>
    public bool IsPartial { get; init; }

    public bool FromCache { get; init; }

    /// <summary>True when the request was parked for later processing rather than answered.</summary>
    public bool Queued { get; init; }

    public long LatencyMs { get; init; }

    /// <summary>Estimated spend in the provider's billing currency.</summary>
    public decimal EstimatedCost { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    [JsonIgnore]
    public bool IsSuccess => ErrorCode is null;

    [JsonIgnore]
    public bool HasToolCalls => ToolCalls is { Count: > 0 };

    public static AIResponse Text(string content, string providerKey, string? model = null, TokenUsage? usage = null)
        => new() { Content = content, ProviderKey = providerKey, Model = model, Usage = usage ?? TokenUsage.Empty };

    public static AIResponse Failure(string errorCode, string errorMessage, string providerKey = "")
        => new()
        {
            Content = string.Empty,
            ProviderKey = providerKey,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            FinishReason = FinishReason.Error
        };
}

public sealed record EmbeddingRequest
{
    public required IReadOnlyList<string> Inputs { get; init; }

    public string? Model { get; init; }

    /// <summary>Requested output dimensionality where the provider supports truncation.</summary>
    public int? Dimensions { get; init; }

    public Guid? TenantId { get; init; }

    public string? CorrelationId { get; init; }
}

public sealed record EmbeddingResponse
{
    public required IReadOnlyList<float[]> Embeddings { get; init; }

    public string? Model { get; init; }

    public string ProviderKey { get; init; } = string.Empty;

    public TokenUsage Usage { get; init; } = TokenUsage.Empty;

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public bool IsSuccess => ErrorCode is null;

    public int Dimensions => Embeddings.Count == 0 ? 0 : Embeddings[0].Length;

    public static EmbeddingResponse Failure(string errorCode, string errorMessage, string providerKey = "")
        => new() { Embeddings = [], ProviderKey = providerKey, ErrorCode = errorCode, ErrorMessage = errorMessage };
}

/// <summary>Direct, single-shot function execution (no conversational context).</summary>
public sealed record FunctionCallRequest
{
    public required string FunctionName { get; init; }

    public required string ArgumentsJson { get; init; }

    public IReadOnlyList<AIFunctionDefinition> AvailableFunctions { get; init; } = [];

    public string? Model { get; init; }

    public Guid? TenantId { get; init; }

    public Guid? AgentId { get; init; }

    public string? CorrelationId { get; init; }
}

public sealed record FunctionCallResponse
{
    public required string FunctionName { get; init; }

    public string? ResultJson { get; init; }

    public bool Succeeded { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public TokenUsage Usage { get; init; } = TokenUsage.Empty;

    public long LatencyMs { get; init; }

    public static FunctionCallResponse Ok(string functionName, string? resultJson, TokenUsage? usage = null, long latencyMs = 0)
        => new() { FunctionName = functionName, ResultJson = resultJson, Succeeded = true, Usage = usage ?? TokenUsage.Empty, LatencyMs = latencyMs };

    public static FunctionCallResponse Failed(string functionName, string errorCode, string errorMessage)
        => new() { FunctionName = functionName, Succeeded = false, ErrorCode = errorCode, ErrorMessage = errorMessage };
}

/// <summary>A model the provider can serve, as reported by its catalogue endpoint.</summary>
public sealed record AIModel
{
    public required string Id { get; init; }

    public string? DisplayName { get; init; }

    public AiProviderKind Provider { get; init; }

    public int ContextWindow { get; init; }

    public bool SupportsStreaming { get; init; } = true;

    public bool SupportsFunctions { get; init; }

    public bool SupportsEmbeddings { get; init; }

    public bool SupportsVision { get; init; }

    /// <summary>Cost per 1,000 prompt tokens in the provider's billing currency.</summary>
    public decimal PromptCostPer1K { get; init; }

    public decimal CompletionCostPer1K { get; init; }

    /// <summary>True for locally hosted models, which keep working while offline.</summary>
    public bool IsLocal { get; init; }

    public decimal EstimateCost(TokenUsage usage)
        => (usage.PromptTokens / 1000m * PromptCostPer1K) + (usage.CompletionTokens / 1000m * CompletionCostPer1K);
}

/// <summary>Health snapshot for a single provider.</summary>
public sealed record ProviderHealth(
    string ProviderKey,
    bool IsAvailable,
    long LatencyMs,
    DateTimeOffset CheckedAt,
    string? Detail = null);
