using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.AIProviders;

/// <summary>
/// Shared plumbing for HTTP-based providers: header construction, timing,
/// error normalisation and server-sent-event parsing.
///
/// Subclasses only translate between the neutral <see cref="AIRequest"/> /
/// <see cref="AIResponse"/> pair and the vendor's wire format.
/// </summary>
public abstract class AiProviderBase : IAIService
{
    protected AiProviderBase(string providerKey, ProviderOptions options, HttpClient httpClient, ILogger logger)
    {
        ProviderKey = providerKey;
        Options = options;
        Http = httpClient;
        Logger = logger;

        ConfigureClient();
    }

    public string ProviderKey { get; }

    public abstract AiProviderKind Kind { get; }

    public virtual bool SupportsOfflineOperation => Options.IsLocal;

    protected ProviderOptions Options { get; }

    protected HttpClient Http { get; }

    protected ILogger Logger { get; }

    private void ConfigureClient()
    {
        if (Http.BaseAddress is null && !string.IsNullOrWhiteSpace(Options.BaseUrl))
        {
            Http.BaseAddress = new Uri(Options.BaseUrl.TrimEnd('/') + "/");
        }

        Http.Timeout = TimeSpan.FromSeconds(Options.TimeoutSeconds);

        if (!Http.DefaultRequestHeaders.Accept.Any())
        {
            Http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        foreach (var header in Options.Headers.Where(h => !Http.DefaultRequestHeaders.Contains(h.Key)))
        {
            Http.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        ApplyAuthentication();
    }

    /// <summary>Vendors differ in how the key is presented; override per provider.</summary>
    protected virtual void ApplyAuthentication()
    {
        if (!string.IsNullOrWhiteSpace(Options.ApiKey))
        {
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Options.ApiKey);
        }
    }

    public abstract Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default);

    public abstract IAsyncEnumerable<AIResponse> StreamAsync(AIRequest request, CancellationToken cancellationToken = default);

    public abstract Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken cancellationToken = default);

    public abstract Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Default function-calling flow: advertise the tools, ask the model to pick
    /// one, and return its arguments. Providers with a dedicated endpoint may
    /// override this.
    /// </summary>
    public virtual async Task<FunctionCallResponse> ExecuteFunctionAsync(FunctionCallRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        var generation = await GenerateAsync(new AIRequest
        {
            Messages =
            [
                AIMessage.System($"Call the function '{request.FunctionName}' with arguments derived from the user payload. Respond with the function call only."),
                AIMessage.User(request.ArgumentsJson)
            ],
            Model = request.Model ?? Options.DefaultModel,
            Functions = request.AvailableFunctions,
            ToolChoice = request.FunctionName,
            Temperature = 0d,
            TenantId = request.TenantId,
            AgentId = request.AgentId,
            CorrelationId = request.CorrelationId
        }, cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();

        if (!generation.IsSuccess)
        {
            return FunctionCallResponse.Failed(request.FunctionName, generation.ErrorCode!, generation.ErrorMessage!);
        }

        var call = generation.ToolCalls?.FirstOrDefault(c =>
            string.Equals(c.Name, request.FunctionName, StringComparison.OrdinalIgnoreCase));

        return FunctionCallResponse.Ok(
            request.FunctionName,
            call?.ArgumentsJson ?? generation.Content,
            generation.Usage,
            stopwatch.ElapsedMilliseconds);
    }

    public virtual async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, probe.Token);

            using var response = await Http
                .GetAsync(Options.HealthPath.TrimStart('/'), HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);

            // 401/403 still proves the endpoint is reachable, which is what a
            // connectivity probe is asking.
            return response.IsSuccessStatusCode ||
                   response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            Logger.LogDebug("Provider {ProviderKey} health probe failed: {Message}", ProviderKey, ex.Message);
            return false;
        }
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    protected static StringContent JsonBody(object payload)
        => new(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");

    protected decimal EstimateCost(TokenUsage usage)
        => (usage.PromptTokens / 1000m * Options.PromptCostPer1K) +
           (usage.CompletionTokens / 1000m * Options.CompletionCostPer1K);

    /// <summary>
    /// Converts a transport or protocol failure into a typed response. The
    /// error codes here are the ones the retry middleware treats as transient.
    /// </summary>
    protected AIResponse Normalise(Exception exception)
    {
        var (code, message) = exception switch
        {
            TaskCanceledException => ("provider.timeout", $"Provider '{ProviderKey}' did not respond within {Options.TimeoutSeconds}s."),
            HttpRequestException http => ("provider.unavailable", $"Provider '{ProviderKey}' is unreachable: {http.Message}"),
            JsonException json => ("provider.malformed_response", $"Provider '{ProviderKey}' returned an unreadable response: {json.Message}"),
            _ => ("provider.failed", exception.Message)
        };

        Logger.LogWarning(exception, "Provider {ProviderKey} failed: {Code}", ProviderKey, code);
        return AIResponse.Failure(code, message, ProviderKey);
    }

    protected async Task<AIResponse?> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        var code = (int)response.StatusCode switch
        {
            429 => "provider.rate_limited",
            401 or 403 => "provider.unauthorized",
            >= 500 => "provider.unavailable",
            _ => "provider.failed"
        };

        Logger.LogWarning(
            "Provider {ProviderKey} returned {StatusCode}: {Body}",
            ProviderKey, (int)response.StatusCode, body.Truncate(500).MaskSensitive());

        return AIResponse.Failure(code, $"{(int)response.StatusCode} {response.ReasonPhrase}: {body.Truncate(400)}", ProviderKey);
    }

    /// <summary>
    /// Reads a text/event-stream body and yields each <c>data:</c> payload.
    /// Terminates on the sentinel <c>[DONE]</c> line used by OpenAI-style APIs.
    /// </summary>
    protected static async IAsyncEnumerable<string> ReadServerSentEventsAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!reader.EndOfStream && !cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);

            if (line is null)
            {
                break;
            }

            if (line.Length == 0 || line.StartsWith(':'))
            {
                continue;
            }

            var payload = line.StartsWith("data:", StringComparison.Ordinal)
                ? line[5..].Trim()
                : line.Trim();

            if (payload is "[DONE]")
            {
                yield break;
            }

            if (payload.Length > 0)
            {
                yield return payload;
            }
        }
    }

    /// <summary>
    /// Approximate token count used when a provider does not report usage.
    /// Four characters per token is a reasonable average for English prose;
    /// register a real <see cref="ITokenCounter"/> if exact billing matters.
    /// </summary>
    protected static int EstimateTokens(string text) => string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);

    protected static string RoleToString(MessageRole role) => role switch
    {
        MessageRole.System => "system",
        MessageRole.User => "user",
        MessageRole.Assistant => "assistant",
        MessageRole.Tool => "tool",
        MessageRole.Function => "function",
        _ => "user"
    };
}
