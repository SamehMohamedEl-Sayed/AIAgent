using System.Net.Http.Json;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.AIProviders.OpenAI;

/// <summary>
/// Adapter for the OpenAI Chat Completions API and any OpenAI-compatible
/// gateway (Azure OpenAI, vLLM, LiteLLM, LocalAI). Endpoint paths come from
/// configuration so a compatible gateway needs no new code.
/// </summary>
public sealed class OpenAIProvider : AiProviderBase
{
    public OpenAIProvider(string providerKey, ProviderOptions options, HttpClient httpClient, ILogger<OpenAIProvider> logger)
        : base(providerKey, options, httpClient, logger)
    {
    }

    public override AiProviderKind Kind => AiProviderKind.OpenAI;

    public override async Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await Http
                .PostAsync(Options.ChatPath.TrimStart('/'), JsonBody(BuildPayload(request, stream: false)), cancellationToken)
                .ConfigureAwait(false);

            var error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            var body = await response.Content
                .ReadFromJsonAsync<ChatCompletionResponse>(JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            stopwatch.Stop();

            var choice = body?.Choices?.FirstOrDefault();
            if (choice is null)
            {
                return AIResponse.Failure("provider.malformed_response", "The provider returned no choices.", ProviderKey);
            }

            var usage = new TokenUsage(body!.Usage?.PromptTokens ?? 0, body.Usage?.CompletionTokens ?? 0);

            return new AIResponse
            {
                Content = choice.Message?.Content ?? string.Empty,
                Model = body.Model ?? request.Model ?? Options.DefaultModel,
                ProviderKey = ProviderKey,
                Usage = usage,
                FinishReason = MapFinishReason(choice.FinishReason),
                ToolCalls = MapToolCalls(choice.Message?.ToolCalls),
                LatencyMs = stopwatch.ElapsedMilliseconds,
                EstimatedCost = EstimateCost(usage)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Normalise(ex);
        }
    }

    public override async IAsyncEnumerable<AIResponse> StreamAsync(
        AIRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        using var message = new HttpRequestMessage(HttpMethod.Post, Options.ChatPath.TrimStart('/'))
        {
            Content = JsonBody(BuildPayload(request, stream: true))
        };

        // C# forbids `yield` inside a catch, so the failure is captured and
        // emitted once control is back in normal flow.
        HttpResponseMessage? response = null;
        AIResponse? transportFailure = null;

        try
        {
            response = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            transportFailure = Normalise(ex);
        }

        if (transportFailure is not null || response is null)
        {
            yield return transportFailure ?? AIResponse.Failure("provider.unavailable", "No response was received.", ProviderKey);
            yield break;
        }

        using (response)
        {
            var error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                yield return error;
                yield break;
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var accumulated = new StringBuilder();
            var usage = TokenUsage.Empty;

            await foreach (var payload in ReadServerSentEventsAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                ChatCompletionChunk? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize<ChatCompletionChunk>(payload, JsonDefaults.Options);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (chunk?.Usage is { } reported)
                {
                    usage = new TokenUsage(reported.PromptTokens, reported.CompletionTokens);
                }

                var delta = chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
                if (string.IsNullOrEmpty(delta))
                {
                    continue;
                }

                accumulated.Append(delta);

                yield return new AIResponse
                {
                    Content = delta,
                    Model = chunk?.Model,
                    ProviderKey = ProviderKey,
                    IsPartial = true
                };
            }

            stopwatch.Stop();

            // Streaming responses often omit usage; fall back to an estimate so
            // cost accounting is never silently zero.
            if (usage.TotalTokens == 0)
            {
                usage = new TokenUsage(
                    request.Messages.Sum(m => EstimateTokens(m.Content)),
                    EstimateTokens(accumulated.ToString()));
            }

            yield return new AIResponse
            {
                Content = accumulated.ToString(),
                Model = request.Model ?? Options.DefaultModel,
                ProviderKey = ProviderKey,
                Usage = usage,
                FinishReason = FinishReason.Stop,
                IsPartial = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                EstimatedCost = EstimateCost(usage)
            };
        }
    }

    public override async Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var model = request.Model ?? Options.EmbeddingModel ?? "text-embedding-3-small";

            using var response = await Http.PostAsync(
                Options.EmbeddingsPath.TrimStart('/'),
                JsonBody(new { model, input = request.Inputs, dimensions = request.Dimensions }),
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return EmbeddingResponse.Failure(
                    (int)response.StatusCode == 429 ? "provider.rate_limited" : "provider.failed",
                    $"{(int)response.StatusCode}: {detail.Truncate(300)}",
                    ProviderKey);
            }

            var body = await response.Content
                .ReadFromJsonAsync<EmbeddingApiResponse>(JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            // The API may return results out of order; index restores the caller's order.
            var ordered = (body?.Data ?? [])
                .OrderBy(d => d.Index)
                .Select(d => d.Embedding ?? [])
                .ToArray();

            return new EmbeddingResponse
            {
                Embeddings = ordered,
                Model = body?.Model ?? model,
                ProviderKey = ProviderKey,
                Usage = new TokenUsage(body?.Usage?.PromptTokens ?? 0, 0)
            };
        }
        catch (Exception ex)
        {
            return EmbeddingResponse.Failure("provider.failed", ex.Message, ProviderKey);
        }
    }

    public override async Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var body = await Http
                .GetFromJsonAsync<ModelListResponse>(Options.ModelsPath.TrimStart('/'), JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            return (body?.Data ?? []).Select(m => new AIModel
            {
                Id = m.Id,
                DisplayName = m.Id,
                Provider = AiProviderKind.OpenAI,
                ContextWindow = InferContextWindow(m.Id),
                SupportsStreaming = true,
                SupportsFunctions = !m.Id.Contains("embedding", StringComparison.OrdinalIgnoreCase),
                SupportsEmbeddings = m.Id.Contains("embedding", StringComparison.OrdinalIgnoreCase),
                IsLocal = Options.IsLocal,
                PromptCostPer1K = Options.PromptCostPer1K,
                CompletionCostPer1K = Options.CompletionCostPer1K
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Logger.LogDebug("Could not list models for {ProviderKey}: {Message}", ProviderKey, ex.Message);
            return [];
        }
    }

    /// <summary>
    /// Best-effort context size by model family. The catalogue endpoint does not
    /// report it, and an under-estimate is safer than an over-estimate.
    /// </summary>
    private static int InferContextWindow(string modelId) => modelId switch
    {
        var id when id.Contains("32k", StringComparison.OrdinalIgnoreCase) => 32_768,
        var id when id.Contains("16k", StringComparison.OrdinalIgnoreCase) => 16_384,
        var id when id.Contains("gpt-4", StringComparison.OrdinalIgnoreCase) => 128_000,
        var id when id.Contains("gpt-3.5", StringComparison.OrdinalIgnoreCase) => 16_384,
        _ => 8_192
    };

    private object BuildPayload(AIRequest request, bool stream)
        => new
        {
            model = request.Model ?? Options.DefaultModel,
            messages = request.Messages.Select(m => new
            {
                role = RoleToString(m.Role),
                content = m.Content,
                name = m.Name,
                tool_call_id = m.ToolCallId
            }),
            temperature = request.Temperature,
            top_p = request.TopP,
            max_tokens = request.MaxTokens,
            stop = request.StopSequences,
            stream,
            stream_options = stream ? new { include_usage = true } : null,
            response_format = request.JsonMode ? new { type = "json_object" } : null,
            tools = request.Functions?.Select(f => new
            {
                type = "function",
                function = new
                {
                    name = f.Name,
                    description = f.Description,
                    parameters = JsonSerializer.Deserialize<JsonElement>(
                        string.IsNullOrWhiteSpace(f.ParametersSchema) ? "{}" : f.ParametersSchema)
                }
            }),
            tool_choice = MapToolChoice(request.ToolChoice)
        };

    private static object? MapToolChoice(string? toolChoice) => toolChoice switch
    {
        null or "auto" => null,
        "none" => "none",
        _ => new { type = "function", function = new { name = toolChoice } }
    };

    private static FinishReason MapFinishReason(string? reason) => reason switch
    {
        "stop" => FinishReason.Stop,
        "length" => FinishReason.Length,
        "tool_calls" or "function_call" => FinishReason.ToolCalls,
        "content_filter" => FinishReason.ContentFilter,
        _ => FinishReason.Stop
    };

    private static IReadOnlyList<AIToolCall>? MapToolCalls(IReadOnlyList<ToolCallPayload>? calls)
        => calls is null or { Count: 0 }
            ? null
            : [.. calls.Select(c => new AIToolCall(c.Id ?? Guid.NewGuid().ToString("N"), c.Function?.Name ?? "unknown", c.Function?.Arguments ?? "{}"))];

    // -----------------------------------------------------------------------
    // Wire contracts
    // -----------------------------------------------------------------------

    private sealed record ChatCompletionResponse
    {
        public string? Model { get; init; }
        public List<Choice>? Choices { get; init; }
        public UsagePayload? Usage { get; init; }
    }

    private sealed record Choice
    {
        public MessagePayload? Message { get; init; }

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; init; }
    }

    private sealed record MessagePayload
    {
        public string? Role { get; init; }
        public string? Content { get; init; }

        [JsonPropertyName("tool_calls")]
        public List<ToolCallPayload>? ToolCalls { get; init; }
    }

    private sealed record ToolCallPayload
    {
        public string? Id { get; init; }
        public FunctionPayload? Function { get; init; }
    }

    private sealed record FunctionPayload
    {
        public string? Name { get; init; }
        public string? Arguments { get; init; }
    }

    private sealed record UsagePayload
    {
        [JsonPropertyName("prompt_tokens")]
        public int PromptTokens { get; init; }

        [JsonPropertyName("completion_tokens")]
        public int CompletionTokens { get; init; }
    }

    private sealed record ChatCompletionChunk
    {
        public string? Model { get; init; }
        public List<ChunkChoice>? Choices { get; init; }
        public UsagePayload? Usage { get; init; }
    }

    private sealed record ChunkChoice
    {
        public DeltaPayload? Delta { get; init; }
    }

    private sealed record DeltaPayload
    {
        public string? Content { get; init; }
    }

    private sealed record EmbeddingApiResponse
    {
        public string? Model { get; init; }
        public List<EmbeddingDatum>? Data { get; init; }
        public UsagePayload? Usage { get; init; }
    }

    private sealed record EmbeddingDatum
    {
        public int Index { get; init; }
        public float[]? Embedding { get; init; }
    }

    private sealed record ModelListResponse
    {
        public List<ModelDatum>? Data { get; init; }
    }

    private sealed record ModelDatum
    {
        public string Id { get; init; } = string.Empty;
    }
}

