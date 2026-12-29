using System.Net.Http.Json;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.AIProviders.Ollama;

/// <summary>
/// Adapter for a local Ollama runtime (<c>http://localhost:11434</c>).
///
/// This is the offline path: because the model runs on the same host, it keeps
/// answering when the internet is unavailable, which is why the failover chain
/// places local providers last as the safety net.
/// </summary>
public sealed class OllamaProvider : AiProviderBase
{
    public OllamaProvider(string providerKey, ProviderOptions options, HttpClient httpClient, ILogger<OllamaProvider> logger)
        : base(providerKey, options, httpClient, logger)
    {
    }

    public override AiProviderKind Kind => AiProviderKind.Ollama;

    /// <summary>Ollama is local by definition, regardless of the configured flag.</summary>
    public override bool SupportsOfflineOperation => true;

    protected override void ApplyAuthentication()
    {
        // A local Ollama has no auth. When fronted by a reverse proxy that does,
        // the configured bearer token is still applied.
        if (!string.IsNullOrWhiteSpace(Options.ApiKey))
        {
            base.ApplyAuthentication();
        }
    }

    public override async Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var payload = BuildChatPayload(request, stream: false);

            using var response = await Http.PostAsync("api/chat", JsonBody(payload), cancellationToken).ConfigureAwait(false);

            var error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            var body = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (body is null)
            {
                return AIResponse.Failure("provider.malformed_response", "Ollama returned an empty body.", ProviderKey);
            }

            var usage = new TokenUsage(body.PromptEvalCount, body.EvalCount);

            return new AIResponse
            {
                Content = body.Message?.Content ?? string.Empty,
                Model = body.Model ?? request.Model ?? Options.DefaultModel,
                ProviderKey = ProviderKey,
                Usage = usage,
                FinishReason = body.Done ? FinishReason.Stop : FinishReason.Length,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                EstimatedCost = EstimateCost(usage),
                ToolCalls = MapToolCalls(body.Message?.ToolCalls)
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
        var payload = BuildChatPayload(request, stream: true);

        using var message = new HttpRequestMessage(HttpMethod.Post, "api/chat") { Content = JsonBody(payload) };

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
            var accumulated = new System.Text.StringBuilder();
            var usage = TokenUsage.Empty;

            // Ollama streams newline-delimited JSON rather than SSE frames.
            using var reader = new StreamReader(stream);

            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                OllamaChatResponse? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize<OllamaChatResponse>(line, JsonDefaults.Options);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (chunk is null)
                {
                    continue;
                }

                var delta = chunk.Message?.Content ?? string.Empty;
                accumulated.Append(delta);

                if (chunk.Done)
                {
                    usage = new TokenUsage(chunk.PromptEvalCount, chunk.EvalCount);
                    break;
                }

                if (delta.Length > 0)
                {
                    yield return new AIResponse
                    {
                        Content = delta,
                        Model = chunk.Model,
                        ProviderKey = ProviderKey,
                        IsPartial = true
                    };
                }
            }

            stopwatch.Stop();

            // Terminal chunk carries the totals so the caller can bill and log once.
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
            var model = request.Model ?? Options.EmbeddingModel ?? "nomic-embed-text";
            var vectors = new List<float[]>(request.Inputs.Count);
            var promptTokens = 0;

            // Ollama's embed endpoint accepts a batch, but older builds only take
            // a single input; looping keeps compatibility with both.
            foreach (var input in request.Inputs)
            {
                using var response = await Http
                    .PostAsync("api/embeddings", JsonBody(new { model, prompt = input }), cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    return EmbeddingResponse.Failure("provider.failed", $"{(int)response.StatusCode}: {detail.Truncate(300)}", ProviderKey);
                }

                var body = await response.Content
                    .ReadFromJsonAsync<OllamaEmbeddingResponse>(JsonDefaults.Options, cancellationToken)
                    .ConfigureAwait(false);

                vectors.Add(body?.Embedding ?? []);
                promptTokens += EstimateTokens(input);
            }

            return new EmbeddingResponse
            {
                Embeddings = vectors,
                Model = model,
                ProviderKey = ProviderKey,
                Usage = new TokenUsage(promptTokens, 0)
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
                .GetFromJsonAsync<OllamaTagsResponse>("api/tags", JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            return (body?.Models ?? []).Select(m => new AIModel
            {
                Id = m.Name,
                DisplayName = m.Name,
                Provider = AiProviderKind.Ollama,
                ContextWindow = 8192,
                SupportsStreaming = true,
                SupportsFunctions = true,
                SupportsEmbeddings = m.Name.Contains("embed", StringComparison.OrdinalIgnoreCase),
                IsLocal = true,
                PromptCostPer1K = 0m,
                CompletionCostPer1K = 0m
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Logger.LogDebug("Could not list Ollama models: {Message}", ex.Message);
            return [];
        }
    }

    public override async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, probe.Token);

            using var response = await Http.GetAsync("api/tags", linked.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return false;
        }
    }

    private object BuildChatPayload(AIRequest request, bool stream)
        => new
        {
            model = request.Model ?? Options.DefaultModel,
            messages = request.Messages.Select(m => new { role = RoleToString(m.Role), content = m.Content }),
            stream,
            format = request.JsonMode ? "json" : null,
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
            options = new
            {
                temperature = request.Temperature,
                top_p = request.TopP,
                num_predict = request.MaxTokens,
                stop = request.StopSequences
            }
        };

    private static IReadOnlyList<AIToolCall>? MapToolCalls(IReadOnlyList<OllamaToolCall>? calls)
        => calls is null or { Count: 0 }
            ? null
            : [.. calls.Select(c => new AIToolCall(
                Guid.NewGuid().ToString("N"),
                c.Function?.Name ?? "unknown",
                c.Function?.Arguments.GetRawText() ?? "{}"))];

    // -----------------------------------------------------------------------
    // Wire contracts
    // -----------------------------------------------------------------------

    private sealed record OllamaChatResponse
    {
        public string? Model { get; init; }
        public OllamaMessage? Message { get; init; }
        public bool Done { get; init; }

        [JsonPropertyName("prompt_eval_count")]
        public int PromptEvalCount { get; init; }

        [JsonPropertyName("eval_count")]
        public int EvalCount { get; init; }
    }

    private sealed record OllamaMessage
    {
        public string? Role { get; init; }
        public string? Content { get; init; }

        [JsonPropertyName("tool_calls")]
        public List<OllamaToolCall>? ToolCalls { get; init; }
    }

    private sealed record OllamaToolCall
    {
        public OllamaFunction? Function { get; init; }
    }

    private sealed record OllamaFunction
    {
        public string? Name { get; init; }
        public JsonElement Arguments { get; init; }
    }

    private sealed record OllamaEmbeddingResponse
    {
        public float[]? Embedding { get; init; }
    }

    private sealed record OllamaTagsResponse
    {
        public List<OllamaModelTag>? Models { get; init; }
    }

    private sealed record OllamaModelTag
    {
        public string Name { get; init; } = string.Empty;
        public long Size { get; init; }
    }
}

