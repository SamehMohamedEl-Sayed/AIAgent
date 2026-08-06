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

namespace AgentSystem.Infrastructure.AIProviders.Claude;

/// <summary>
/// Adapter for the Anthropic Messages API.
///
/// Two structural differences from OpenAI-style APIs are handled here:
/// the system prompt is a top-level field rather than a message, and
/// consecutive same-role turns must be merged before sending.
/// </summary>
public sealed class ClaudeProvider : AiProviderBase
{
    /// <summary>Sent as <c>anthropic-version</c> when configuration does not override it.</summary>
    private const string DefaultApiVersion = "2023-06-01";

    public ClaudeProvider(string providerKey, ProviderOptions options, HttpClient httpClient, ILogger<ClaudeProvider> logger)
        : base(providerKey, options, httpClient, logger)
    {
    }

    public override AiProviderKind Kind => AiProviderKind.Claude;

    protected override void ApplyAuthentication()
    {
        // Anthropic uses x-api-key, not an Authorization bearer header.
        if (!string.IsNullOrWhiteSpace(Options.ApiKey) && !Http.DefaultRequestHeaders.Contains("x-api-key"))
        {
            Http.DefaultRequestHeaders.TryAddWithoutValidation("x-api-key", Options.ApiKey);
        }

        if (!Http.DefaultRequestHeaders.Contains("anthropic-version"))
        {
            Http.DefaultRequestHeaders.TryAddWithoutValidation("anthropic-version", Options.ApiVersion ?? DefaultApiVersion);
        }
    }

    public override async Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await Http
                .PostAsync("v1/messages", JsonBody(BuildPayload(request, stream: false)), cancellationToken)
                .ConfigureAwait(false);

            var error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            var body = await response.Content
                .ReadFromJsonAsync<MessageResponse>(JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            stopwatch.Stop();

            if (body is null)
            {
                return AIResponse.Failure("provider.malformed_response", "Claude returned an empty body.", ProviderKey);
            }

            var text = string.Concat(body.Content?
                .Where(c => c.Type == "text")
                .Select(c => c.Text) ?? []);

            var toolCalls = body.Content?
                .Where(c => c.Type == "tool_use")
                .Select(c => new AIToolCall(c.Id ?? Guid.NewGuid().ToString("N"), c.Name ?? "unknown", c.Input?.GetRawText() ?? "{}"))
                .ToArray();

            var usage = new TokenUsage(body.Usage?.InputTokens ?? 0, body.Usage?.OutputTokens ?? 0);

            return new AIResponse
            {
                Content = text,
                Model = body.Model ?? request.Model ?? Options.DefaultModel,
                ProviderKey = ProviderKey,
                Usage = usage,
                FinishReason = MapStopReason(body.StopReason),
                ToolCalls = toolCalls is { Length: > 0 } ? toolCalls : null,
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

        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/messages")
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
            var promptTokens = 0;
            var completionTokens = 0;

            await foreach (var payload in ReadServerSentEventsAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                StreamEvent? evt;
                try
                {
                    evt = JsonSerializer.Deserialize<StreamEvent>(payload, JsonDefaults.Options);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (evt is null)
                {
                    continue;
                }

                switch (evt.Type)
                {
                    case "message_start":
                        promptTokens = evt.Message?.Usage?.InputTokens ?? 0;
                        break;

                    case "content_block_delta" when evt.Delta?.Text is { Length: > 0 } delta:
                        accumulated.Append(delta);
                        yield return new AIResponse
                        {
                            Content = delta,
                            Model = request.Model ?? Options.DefaultModel,
                            ProviderKey = ProviderKey,
                            IsPartial = true
                        };
                        break;

                    case "message_delta":
                        completionTokens = evt.Usage?.OutputTokens ?? completionTokens;
                        break;

                    case "error":
                        yield return AIResponse.Failure("provider.failed", evt.Error?.Message ?? "Streaming error.", ProviderKey);
                        yield break;
                }
            }

            stopwatch.Stop();

            var usage = new TokenUsage(promptTokens, completionTokens);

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

    /// <summary>
    /// Anthropic exposes no embeddings endpoint. Returning an explicit failure
    /// lets the provider factory fall through to one that does, rather than
    /// silently producing empty vectors.
    /// </summary>
    public override Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(EmbeddingResponse.Failure(
            "provider.embeddings_unsupported",
            "This provider does not offer an embeddings endpoint. Configure a separate embedding provider.",
            ProviderKey));

    /// <summary>
    /// The catalogue is served from configuration because the Messages API has
    /// no discovery endpoint that reports pricing or context sizes.
    /// </summary>
    public override Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        var model = new AIModel
        {
            Id = Options.DefaultModel,
            DisplayName = Options.DefaultModel,
            Provider = AiProviderKind.Claude,
            ContextWindow = 200_000,
            SupportsStreaming = true,
            SupportsFunctions = true,
            SupportsEmbeddings = false,
            SupportsVision = true,
            IsLocal = false,
            PromptCostPer1K = Options.PromptCostPer1K,
            CompletionCostPer1K = Options.CompletionCostPer1K
        };

        return Task.FromResult<IEnumerable<AIModel>>([model]);
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, probe.Token);

            // A one-token request is the cheapest reliable liveness check.
            using var response = await Http.PostAsync(
                "v1/messages",
                JsonBody(new
                {
                    model = Options.DefaultModel,
                    max_tokens = 1,
                    messages = new[] { new { role = "user", content = "ping" } }
                }),
                linked.Token).ConfigureAwait(false);

            return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.TooManyRequests;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }

    private object BuildPayload(AIRequest request, bool stream)
    {
        var system = string.Join(
            "\n\n",
            request.Messages.Where(m => m.Role == MessageRole.System).Select(m => m.Content));

        var turns = MergeConsecutiveRoles(
            request.Messages.Where(m => m.Role != MessageRole.System).ToArray());

        return new
        {
            model = request.Model ?? Options.DefaultModel,
            system = string.IsNullOrWhiteSpace(system) ? null : system,
            messages = turns.Select(m => new { role = RoleToString(m.Role), content = m.Content }),
            max_tokens = request.MaxTokens,
            temperature = request.Temperature,
            top_p = request.TopP,
            stop_sequences = request.StopSequences,
            stream,
            tools = request.Functions?.Select(f => new
            {
                name = f.Name,
                description = f.Description,
                input_schema = JsonSerializer.Deserialize<JsonElement>(
                    string.IsNullOrWhiteSpace(f.ParametersSchema) ? "{}" : f.ParametersSchema)
            })
        };
    }

    /// <summary>
    /// The Messages API rejects two consecutive turns with the same role, which
    /// is easy to produce when tool results are appended. Merging keeps the
    /// caller free to build the history naturally.
    /// </summary>
    internal static IReadOnlyList<AIMessage> MergeConsecutiveRoles(IReadOnlyList<AIMessage> messages)
    {
        if (messages.Count <= 1)
        {
            return messages;
        }

        var merged = new List<AIMessage>(messages.Count) { messages[0] };

        for (var i = 1; i < messages.Count; i++)
        {
            var current = messages[i];
            var previous = merged[^1];

            if (NormaliseRole(current.Role) == NormaliseRole(previous.Role))
            {
                merged[^1] = previous with { Content = $"{previous.Content}\n\n{current.Content}" };
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    /// <summary>Tool and function turns are presented to Claude as user turns.</summary>
    private static MessageRole NormaliseRole(MessageRole role)
        => role is MessageRole.Tool or MessageRole.Function ? MessageRole.User : role;

    private static FinishReason MapStopReason(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => FinishReason.Stop,
        "max_tokens" => FinishReason.Length,
        "tool_use" => FinishReason.ToolCalls,
        _ => FinishReason.Stop
    };

    // -----------------------------------------------------------------------
    // Wire contracts
    // -----------------------------------------------------------------------

    private sealed record MessageResponse
    {
        public string? Model { get; init; }
        public List<ContentBlock>? Content { get; init; }

        [JsonPropertyName("stop_reason")]
        public string? StopReason { get; init; }

        public UsagePayload? Usage { get; init; }
    }

    private sealed record ContentBlock
    {
        public string? Type { get; init; }
        public string? Text { get; init; }
        public string? Id { get; init; }
        public string? Name { get; init; }
        public JsonElement? Input { get; init; }
    }

    private sealed record UsagePayload
    {
        [JsonPropertyName("input_tokens")]
        public int InputTokens { get; init; }

        [JsonPropertyName("output_tokens")]
        public int OutputTokens { get; init; }
    }

    private sealed record StreamEvent
    {
        public string? Type { get; init; }
        public MessageResponse? Message { get; init; }
        public DeltaBlock? Delta { get; init; }
        public UsagePayload? Usage { get; init; }
        public ErrorBlock? Error { get; init; }
    }

    private sealed record DeltaBlock
    {
        public string? Type { get; init; }
        public string? Text { get; init; }
    }

    private sealed record ErrorBlock
    {
        public string? Type { get; init; }
        public string? Message { get; init; }
    }
}

