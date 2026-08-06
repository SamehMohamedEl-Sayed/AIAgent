using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Enums;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Implementations;

/// <summary>
/// The "build an agent without writing code" path. Capabilities come from the
/// agent's configuration rather than from attributed methods: each entry under
/// the <c>capabilities</c> configuration key becomes a prompt template that is
/// rendered with the caller's arguments and sent to the model.
///
/// Template syntax is <c>{{argumentName}}</c>. Anything the caller does not
/// supply renders as an empty string.
/// </summary>
[AgentType(Domain.Enums.AgentType.Custom)]
public sealed class GenericAgent : BaseAgent
{
    private readonly IDataProviderFactory _dataProviders;

    public GenericAgent(IDataProviderFactory dataProviders, ILogger<GenericAgent> logger)
        : base(logger)
        => _dataProviders = dataProviders;

    public override AgentType AgentType => AgentType.Custom;

    /// <summary>
    /// Reads the declarative capability definitions out of the agent's
    /// configuration and turns each into an executable descriptor.
    /// </summary>
    protected override void ConfigureCapabilities(IDictionary<string, CapabilityDescriptor> capabilities)
    {
        var definitions = Configuration.GetValue<List<TemplateCapability>>("capabilities") ?? [];

        foreach (var definition in definitions.Where(d => !string.IsNullOrWhiteSpace(d.Name)))
        {
            capabilities[definition.Name] = new CapabilityDescriptor(
                definition.Name,
                definition.Description,
                definition.InputSchema ?? "{}",
                definition.OutputSchema,
                definition.RequiredPermissions ?? [],
                definition.Cacheable,
                definition.CacheSeconds ?? 300,
                (request, context) => RunTemplateAsync(definition, request, context));
        }
    }

    /// <summary>
    /// Always-available fallback: send a free-text prompt straight to the model
    /// with the agent's configured system prompt applied.
    /// </summary>
    [AgentCapability("Prompt",
        Description = "Sends a free-text prompt to the agent's configured model.",
        RequiredPermissions = [Permissions.ExecuteAgent],
        InputSchema = """{ "type": "object", "properties": { "prompt": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> PromptAsync(AgentExecutionRequest request, AgentContext context)
    {
        var prompt = request.Prompt
                     ?? (request.Arguments.TryGetProperty("prompt", out var element) ? element.GetString() : null);

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return AgentExecutionResult.Fail("agent.prompt_required", "A 'prompt' is required.");
        }

        var response = await AskAsync(context, prompt).ConfigureAwait(false);

        return response.IsSuccess
            ? AgentExecutionResult.Ok(
                    response.Content,
                    null,
                    new TokenUsage(response.Usage.PromptTokens, response.Usage.CompletionTokens),
                    response.EstimatedCost)
                .WithAttribution(response.ProviderKey, response.Model, response.FromCache)
            : AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
    }

    /// <summary>
    /// Reads rows from one of the agent's declared data sources so a workflow
    /// can be assembled entirely from configuration.
    /// </summary>
    [AgentCapability("QueryDataSource",
        Description = "Runs a parameterised query against one of the agent's declared data sources.",
        RequiredPermissions = [Permissions.ViewData],
        InputSchema = """{ "type": "object", "required": ["kind", "query"], "properties": { "kind": { "type": "string" }, "query": { "type": "string" }, "parameters": { "type": "object" } } }""")]
    public async Task<AgentExecutionResult> QueryDataSourceAsync(AgentExecutionRequest request, AgentContext context)
    {
        var kind = request.Arguments.TryGetProperty("kind", out var kindElement) ? kindElement.GetString() : null;
        var query = request.Arguments.TryGetProperty("query", out var queryElement) ? queryElement.GetString() : null;

        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(query))
        {
            return AgentExecutionResult.Fail("agent.datasource_args_invalid", "'kind' and 'query' are required.");
        }

        if (!_dataProviders.IsRegistered(kind))
        {
            return AgentExecutionResult.Fail(
                "agent.datasource_unknown",
                $"No data provider is registered for kind '{kind}'. Registered: {string.Join(", ", _dataProviders.RegisteredKinds)}.");
        }

        object? parameters = request.Arguments.TryGetProperty("parameters", out var parametersElement)
            ? parametersElement.GetRawText().FromJson<Dictionary<string, object?>>()
            : null;

        try
        {
            var rows = await _dataProviders.Get(kind)
                .QueryAsync<Dictionary<string, object?>>(query, parameters, context.CancellationToken)
                .ConfigureAwait(false);

            var materialised = rows.ToArray();
            return AgentExecutionResult.Data(materialised, $"Returned {materialised.Length} row(s) from '{kind}'.");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Data source query failed on {Kind} for agent {AgentName}", kind, context.AgentName);
            return AgentExecutionResult.Fail("agent.datasource_failed", ex.Message);
        }
    }

    private async Task<AgentExecutionResult> RunTemplateAsync(
        TemplateCapability definition,
        AgentExecutionRequest request,
        AgentContext context)
    {
        var prompt = RenderTemplate(definition.PromptTemplate, request);

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return AgentExecutionResult.Fail("agent.template_empty", $"Capability '{definition.Name}' rendered an empty prompt.");
        }

        var response = await AskAsync(context, prompt, jsonMode: definition.JsonOutput).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            return AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
        }

        return AgentExecutionResult.Ok(
                definition.JsonOutput ? null : response.Content,
                definition.JsonOutput ? response.Content : null,
                new TokenUsage(response.Usage.PromptTokens, response.Usage.CompletionTokens),
                response.EstimatedCost)
            .WithAttribution(response.ProviderKey, response.Model, response.FromCache);
    }

    /// <summary>
    /// Substitutes <c>{{name}}</c> placeholders with the matching argument.
    /// Values are inserted verbatim - templates are authored by administrators,
    /// not end users, and the surrounding permission checks still apply.
    /// </summary>
    internal static string RenderTemplate(string template, AgentExecutionRequest request)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return string.Empty;
        }

        var rendered = template;
        var arguments = request.Arguments;

        if (arguments.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                var value = property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText();

                rendered = rendered.Replace($"{{{{{property.Name}}}}}", value, StringComparison.OrdinalIgnoreCase);
            }
        }

        if (request.Prompt is not null)
        {
            rendered = rendered.Replace("{{prompt}}", request.Prompt, StringComparison.OrdinalIgnoreCase);
        }

        // Drop any placeholder the caller did not supply.
        return System.Text.RegularExpressions.Regex.Replace(
            rendered, @"\{\{\s*\w+\s*\}\}", string.Empty, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(250));
    }

    /// <summary>Shape of one entry in the agent configuration's <c>capabilities</c> array.</summary>
    public sealed class TemplateCapability
    {
        public string Name { get; set; } = string.Empty;

        public string? Description { get; set; }

        /// <summary>Prompt body with <c>{{argument}}</c> placeholders.</summary>
        public string PromptTemplate { get; set; } = string.Empty;

        public string? InputSchema { get; set; }

        public string? OutputSchema { get; set; }

        public string[]? RequiredPermissions { get; set; }

        /// <summary>Ask the provider for JSON and return it as structured data.</summary>
        public bool JsonOutput { get; set; }

        public bool Cacheable { get; set; }

        public int? CacheSeconds { get; set; }
    }
}
