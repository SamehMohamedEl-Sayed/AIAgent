using System.Runtime.CompilerServices;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.AIProviders.Custom;

/// <summary>
/// Generic adapter for any OpenAI-compatible HTTP endpoint that is not one of
/// the first-class providers: an internal gateway, a self-hosted vLLM, LiteLLM,
/// LocalAI, or a vendor behind a compatibility shim.
///
/// It reuses the OpenAI wire format but takes every path and header from
/// configuration, so integrating one of these is a settings change with no code.
/// For a genuinely different protocol, derive from <see cref="AiProviderBase"/>
/// instead - see the customisation guide, "Adding an AI provider".
/// </summary>
public sealed class CustomHttpProvider : AiProviderBase
{
    private readonly OpenAI.OpenAIProvider _inner;

    public CustomHttpProvider(
        string providerKey,
        ProviderOptions options,
        HttpClient httpClient,
        ILogger<CustomHttpProvider> logger,
        ILogger<OpenAI.OpenAIProvider> innerLogger)
        : base(providerKey, options, httpClient, logger)
        => _inner = new OpenAI.OpenAIProvider(providerKey, options, httpClient, innerLogger);

    public override AiProviderKind Kind => AiProviderKind.Custom;

    public override Task<AIResponse> GenerateAsync(AIRequest request, CancellationToken cancellationToken = default)
        => _inner.GenerateAsync(request, cancellationToken);

    public override IAsyncEnumerable<AIResponse> StreamAsync(AIRequest request, CancellationToken cancellationToken = default)
        => _inner.StreamAsync(request, cancellationToken);

    public override Task<EmbeddingResponse> CreateEmbeddingAsync(EmbeddingRequest request, CancellationToken cancellationToken = default)
        => _inner.CreateEmbeddingAsync(request, cancellationToken);

    public override Task<FunctionCallResponse> ExecuteFunctionAsync(FunctionCallRequest request, CancellationToken cancellationToken = default)
        => _inner.ExecuteFunctionAsync(request, cancellationToken);

    public override async Task<IEnumerable<AIModel>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = (await _inner.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false)).ToArray();

        // A gateway may not implement /models; advertise the configured default
        // so the catalogue is never empty.
        if (models.Length > 0)
        {
            return models.Select(m => m with { Provider = AiProviderKind.Custom });
        }

        return
        [
            new AIModel
            {
                Id = Options.DefaultModel,
                DisplayName = Options.DefaultModel,
                Provider = AiProviderKind.Custom,
                ContextWindow = 8192,
                SupportsStreaming = true,
                SupportsFunctions = true,
                SupportsEmbeddings = !string.IsNullOrWhiteSpace(Options.EmbeddingModel),
                IsLocal = Options.IsLocal,
                PromptCostPer1K = Options.PromptCostPer1K,
                CompletionCostPer1K = Options.CompletionCostPer1K
            }
        ];
    }
}
