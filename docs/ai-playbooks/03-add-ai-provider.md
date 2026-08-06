# Playbook 03 — Add or replace an AI provider

## Step 0 — Does it speak the OpenAI wire format?

If the back-end accepts OpenAI-shaped `/v1/chat/completions` requests — Azure
OpenAI, vLLM, LiteLLM, LocalAI, most internal gateways — **write no code**. Add a
`Custom` provider and point the paths at it:

```json
"AI": {
  "Providers": {
    "internal-gateway": {
      "Kind": "Custom",
      "Enabled": true,
      "BaseUrl": "https://ai-gateway.internal",
      "ApiKey": "",
      "DefaultModel": "mixtral-8x7b",
      "EmbeddingModel": "bge-large",
      "ChatPath": "/openai/v1/chat/completions",
      "EmbeddingsPath": "/openai/v1/embeddings",
      "ModelsPath": "/openai/v1/models",
      "HealthPath": "/healthz",
      "TimeoutSeconds": 120,
      "MaxRetries": 3,
      "Headers": { "X-Gateway-Tenant": "finance" },
      "PromptCostPer1K": 0.0,
      "CompletionCostPer1K": 0.0
    }
  },
  "FailoverOrder": [ "internal-gateway", "openai", "ollama" ]
}
```

Point an agent at it by setting its `providerKey` to `internal-gateway`. Done.

Only continue if the protocol is genuinely different.

## Step 1 — Derive from AiProviderBase

Create `src/AgentSystem.Infrastructure/AIProviders/<Vendor>/<Vendor>Provider.cs`.

`AiProviderBase` already supplies: HTTP client configuration, authentication
header application, timing, error normalisation, SSE parsing, token estimation
and cost calculation. You implement only the translation.

```csharp
using System.Net.Http.Json;          // required for ReadFromJsonAsync
using System.Runtime.CompilerServices;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.AIProviders.Bedrock;

public sealed class BedrockProvider : AiProviderBase
{
    public BedrockProvider(string providerKey, ProviderOptions options,
                           HttpClient httpClient, ILogger<BedrockProvider> logger)
        : base(providerKey, options, httpClient, logger)
    {
    }

    public override AiProviderKind Kind => AiProviderKind.Custom;

    /// <summary>True only for a locally hosted runtime that survives a network outage.</summary>
    public override bool SupportsOfflineOperation => Options.IsLocal;

    protected override void ApplyAuthentication()
    {
        // Override when the vendor does not use a bearer header.
        if (!string.IsNullOrWhiteSpace(Options.ApiKey))
        {
            Http.DefaultRequestHeaders.TryAddWithoutValidation("x-vendor-key", Options.ApiKey);
        }
    }

    public override async Task<AIResponse> GenerateAsync(
        AIRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var response = await Http
                .PostAsync("invoke", JsonBody(BuildPayload(request)), cancellationToken)
                .ConfigureAwait(false);

            // Normalises 429 / 401 / 5xx into the codes the retry middleware knows.
            var error = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            var body = await response.Content
                .ReadFromJsonAsync<VendorResponse>(JsonDefaults.Options, cancellationToken)
                .ConfigureAwait(false);

            stopwatch.Stop();

            var usage = new TokenUsage(body?.InputTokens ?? 0, body?.OutputTokens ?? 0);

            return new AIResponse
            {
                Content = body?.Text ?? string.Empty,
                Model = body?.Model ?? request.Model ?? Options.DefaultModel,
                ProviderKey = ProviderKey,
                Usage = usage,
                FinishReason = FinishReason.Stop,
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
        // C# forbids `yield` inside a catch: capture, then yield outside.
        HttpResponseMessage? response = null;
        AIResponse? transportFailure = null;

        using var message = new HttpRequestMessage(HttpMethod.Post, "invoke-stream")
        {
            Content = JsonBody(BuildPayload(request))
        };

        try
        {
            response = await Http
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            transportFailure = Normalise(ex);
        }

        if (transportFailure is not null || response is null)
        {
            yield return transportFailure
                ?? AIResponse.Failure("provider.unavailable", "No response was received.", ProviderKey);
            yield break;
        }

        using (response)
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var accumulated = new System.Text.StringBuilder();

            await foreach (var payload in ReadServerSentEventsAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                // Parse a delta, append, and yield a partial.
                accumulated.Append(payload);

                yield return new AIResponse
                {
                    Content = payload, ProviderKey = ProviderKey, IsPartial = true
                };
            }

            // The terminal chunk must be non-partial and carry the totals.
            yield return new AIResponse
            {
                Content = accumulated.ToString(),
                ProviderKey = ProviderKey,
                Usage = new TokenUsage(
                    request.Messages.Sum(m => EstimateTokens(m.Content)),
                    EstimateTokens(accumulated.ToString())),
                FinishReason = FinishReason.Stop,
                IsPartial = false
            };
        }
    }

    public override Task<EmbeddingResponse> CreateEmbeddingAsync(
        EmbeddingRequest request, CancellationToken cancellationToken = default)
        // Return this exact code if the vendor has no embeddings endpoint: the
        // resilient decorator treats it as "not my job" and moves on, rather
        // than marking the provider unhealthy.
        => Task.FromResult(EmbeddingResponse.Failure(
            "provider.embeddings_unsupported",
            "This provider does not offer an embeddings endpoint.",
            ProviderKey));

    public override Task<IEnumerable<AIModel>> GetAvailableModelsAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult<IEnumerable<AIModel>>(
        [
            new AIModel
            {
                Id = Options.DefaultModel,
                Provider = Kind,
                ContextWindow = 200_000,
                SupportsStreaming = true,
                SupportsFunctions = true,
                IsLocal = Options.IsLocal,
                PromptCostPer1K = Options.PromptCostPer1K,
                CompletionCostPer1K = Options.CompletionCostPer1K
            }
        ]);
}
```

## Step 2 — Wire it into the factory

`src/AgentSystem.Infrastructure/AIProviders/AiProviderFactory.cs`, in `Build`:

```csharp
IAIService provider = kind switch
{
    AiProviderKind.Ollama => new OllamaProvider(...),
    AiProviderKind.OpenAI => new OpenAIProvider(...),
    AiProviderKind.Claude => new ClaudeProvider(...),
    _ => new BedrockProvider(key, options, httpClient,
             _services.GetRequiredService<ILogger<BedrockProvider>>())
};
```

If the vendor deserves its own discriminator, add a member to `AiProviderKind` in
`src/AgentSystem.Domain/Enums/Enums.cs` and match on it.

You do **not** need to register the class in DI. The factory constructs it and
wraps it in `ResilientAiService` automatically, which is what gives it caching,
failover, offline queueing and metrics.

## Step 3 — Understand the raw / decorated split

This trips people up:

| Method | Returns | Used by |
| --- | --- | --- |
| `IAIProviderFactory.Get(key)` | **decorated** provider | all application code |
| `AiProviderFactory.GetRaw(key)` | bare adapter | `ResilientAiService`, health probes |
| `GetFailoverChain(key)` | **raw** adapters | `ResilientAiService` |

The chain returns raw adapters deliberately: if it returned decorated ones, each
hop would re-enter failover and recurse. Never change `GetFailoverChain` to
return `Get(...)`.

## Step 4 — Error codes matter

`Normalise(ex)` and `ReadErrorAsync(response, ct)` produce codes the rest of the
system keys on. Use them rather than inventing codes:

| Code | Produced by | Effect |
| --- | --- | --- |
| `provider.timeout` | `TaskCanceledException` | retried, fails over |
| `provider.unavailable` | `HttpRequestException`, 5xx | retried, fails over |
| `provider.rate_limited` | 429 | retried, fails over |
| `provider.unauthorized` | 401/403 | not retried |
| `provider.malformed_response` | `JsonException` | not retried |
| `provider.embeddings_unsupported` | you, explicitly | skipped silently in the embedding chain |

Returning an unrecognised code means the request will not be retried and will not
fail over.

## Step 5 — Configure

```json
"AI": {
  "Providers": {
    "bedrock": {
      "Kind": "Custom",
      "Enabled": true,
      "BaseUrl": "https://bedrock-runtime.eu-west-1.amazonaws.com",
      "DefaultModel": "anthropic.claude-3-sonnet",
      "TimeoutSeconds": 120,
      "MaxRetries": 3,
      "CircuitBreakerThreshold": 5,
      "CircuitBreakerDurationSeconds": 30,
      "PromptCostPer1K": 0.003,
      "CompletionCostPer1K": 0.015
    }
  }
}
```

Supply the key out of band:

```bash
dotnet user-secrets set "AI:Providers:bedrock:ApiKey" "..." --project src/AgentSystem.API
```

Each provider gets its own named `HttpClient` (`ai:{key}`) with an independent
Polly retry and circuit-breaker policy, registered in
`InfrastructureServiceCollectionExtensions.AddAiProviders`. That happens
automatically for any enabled provider in configuration.

## Step 6 — Test

Unit-test the translation, not the network. Use a stub `HttpMessageHandler`:

```csharp
private static HttpClient StubbedClient(HttpStatusCode status, string body)
    => new(new StubHandler(status, body)) { BaseAddress = new Uri("https://stub.local/") };

[Fact]
public async Task A_429_becomes_a_rate_limited_error()
{
    var provider = new BedrockProvider("bedrock", new ProviderOptions(),
        StubbedClient(HttpStatusCode.TooManyRequests, "{}"),
        NullLogger<BedrockProvider>.Instance);

    var response = await provider.GenerateAsync(new AIRequest { Messages = [AIMessage.User("hi")] });

    response.IsSuccess.Should().BeFalse();
    response.ErrorCode.Should().Be("provider.rate_limited");
}

[Fact]
public async Task A_successful_call_reports_usage_and_cost()
{
    // ... assert Usage, EstimatedCost, ProviderKey, Model
}
```

Also assert that the **terminal streaming chunk** is non-partial and carries
usage — the runtime relies on that to close out the execution record.

## Step 7 — Verify

```bash
dotnet build AgentSystem.sln && dotnet test
```

```bash
curl -s http://localhost:5000/api/v1/system/status -H "Authorization: Bearer $TOKEN" | jq '.providers'
curl -s "http://localhost:5000/api/v1/system/models?provider=bedrock" -H "Authorization: Bearer $TOKEN" | jq
curl -s -X POST http://localhost:5000/api/v1/system/connectivity/probe -H "Authorization: Bearer $TOKEN"
```

`providers` should list the new key with `isAvailable: true`. If it shows false,
`IsAvailableAsync` is failing — check `HealthPath`, or override the method.

## Step 8 — Document

Add the adapter to `docs/source/03-ai-provider-integration.md`, then regenerate
the PDFs.

## Checklist

- [ ] confirmed the vendor is not OpenAI-compatible (else configuration only)
- [ ] derives from `AiProviderBase`
- [ ] `using System.Net.Http.Json;` present if using `ReadFromJsonAsync`
- [ ] streaming captures transport failures outside the `catch`
- [ ] terminal streaming chunk is non-partial and carries usage
- [ ] uses `Normalise` / `ReadErrorAsync` so error codes are recognised
- [ ] `provider.embeddings_unsupported` returned if there is no embeddings endpoint
- [ ] added to `AiProviderFactory.Build`
- [ ] `GetFailoverChain` still returns raw adapters
- [ ] costs configured, API key in a secret store
- [ ] tests cover success, 429, transport failure, streaming terminal chunk
- [ ] `/api/v1/system/status` reports it reachable
