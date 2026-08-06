using AgentSystem.Application.UseCases.Agents;
using AgentSystem.Application.UseCases.Conversations;
using AgentSystem.Application.UseCases.Documents;
using AgentSystem.Application.UseCases.Permissions;
using FluentValidation;

namespace AgentSystem.Application.Validators;

/// <summary>
/// Request-shape validation. Business rules stay in the domain; these rules
/// exist so a malformed request is rejected before a handler or the database
/// is touched.
/// </summary>
public sealed class CreateAgentCommandValidator : AbstractValidator<CreateAgentCommand>
{
    public CreateAgentCommandValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("An agent name is required.")
            .MaximumLength(200)
            .Matches(@"^[\w\s\-\.\(\)]+$").WithMessage("The agent name may only contain letters, digits, spaces and - . ( ) characters.");

        RuleFor(x => x.Description).MaximumLength(2000);

        RuleFor(x => x.ProviderKey).NotEmpty().MaximumLength(50);

        RuleFor(x => x.Model).NotEmpty().MaximumLength(200);

        RuleFor(x => x.Temperature).InclusiveBetween(0d, 2d);

        RuleFor(x => x.MaxTokens).InclusiveBetween(1, 1_000_000);

        RuleFor(x => x.TimeoutSeconds).InclusiveBetween(1, 3_600);

        RuleFor(x => x.MaxRetries).InclusiveBetween(0, 10);

        RuleFor(x => x.MemoryWindow).InclusiveBetween(0, 500);

        RuleFor(x => x.SystemPrompt).MaximumLength(20_000);

        RuleFor(x => x.ImplementationType)
            .NotEmpty()
            .When(x => x.Type == Domain.Enums.AgentType.Custom)
            .WithMessage("A Custom agent must declare the implementation type that provides its behaviour.");

        RuleForEach(x => x.Capabilities).ChildRules(capability =>
        {
            capability.RuleFor(c => c.Name).NotEmpty().MaximumLength(100);
            capability.RuleFor(c => c.InputSchema).NotEmpty().Must(BeValidJson).WithMessage("The input schema must be valid JSON.");
        });

        RuleForEach(x => x.DataSources).ChildRules(source =>
        {
            source.RuleFor(s => s.Key).NotEmpty().MaximumLength(100);
            source.RuleFor(s => s.Kind).NotEmpty().Must(kind =>
                    new[] { "sql", "vector", "excel", "csv", "rest" }.Contains(kind.ToLowerInvariant()))
                .WithMessage("The data source kind must be one of: sql, vector, excel, csv, rest.");
            source.RuleFor(s => s.ConnectionRef).NotEmpty();
        });
    }

    internal static bool BeValidJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(json);
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}

public sealed class UpdateAgentCommandValidator : AbstractValidator<UpdateAgentCommand>
{
    public UpdateAgentCommandValidator()
    {
        RuleFor(x => x.AgentId).NotEmpty();
        RuleFor(x => x.Name).MaximumLength(200).When(x => x.Name is not null);
        RuleFor(x => x.Description).MaximumLength(2000).When(x => x.Description is not null);
        RuleFor(x => x.Temperature!.Value).InclusiveBetween(0d, 2d).When(x => x.Temperature.HasValue);
        RuleFor(x => x.MaxTokens!.Value).InclusiveBetween(1, 1_000_000).When(x => x.MaxTokens.HasValue);
        RuleFor(x => x.TimeoutSeconds!.Value).InclusiveBetween(1, 3_600).When(x => x.TimeoutSeconds.HasValue);
        RuleFor(x => x.MaxRetries!.Value).InclusiveBetween(0, 10).When(x => x.MaxRetries.HasValue);
        RuleFor(x => x.MemoryWindow!.Value).InclusiveBetween(0, 500).When(x => x.MemoryWindow.HasValue);
    }
}

public sealed class ExecuteAgentCommandValidator : AbstractValidator<ExecuteAgentCommand>
{
    public ExecuteAgentCommandValidator()
    {
        RuleFor(x => x.AgentId).NotEmpty();

        RuleFor(x => x.Capability).NotEmpty().MaximumLength(100);

        RuleFor(x => x.ArgumentsJson)
            .Must(CreateAgentCommandValidator.BeValidJson)
            .WithMessage("Arguments must be valid JSON.");

        RuleFor(x => x.Prompt).MaximumLength(100_000);

        RuleFor(x => x.TimeoutSecondsOverride!.Value)
            .InclusiveBetween(1, 3_600)
            .When(x => x.TimeoutSecondsOverride.HasValue);
    }
}

public sealed class ExecuteAgentBatchCommandValidator : AbstractValidator<ExecuteAgentBatchCommand>
{
    public ExecuteAgentBatchCommandValidator()
    {
        RuleFor(x => x.AgentId).NotEmpty();
        RuleFor(x => x.Capability).NotEmpty();
        RuleFor(x => x.ArgumentSets).NotEmpty().Must(s => s.Count <= ExecuteAgentBatchHandler.MaxBatchSize)
            .WithMessage($"A batch may contain at most {ExecuteAgentBatchHandler.MaxBatchSize} items.");
        RuleFor(x => x.MaxDegreeOfParallelism).InclusiveBetween(1, 32);
        RuleForEach(x => x.ArgumentSets).Must(CreateAgentCommandValidator.BeValidJson)
            .WithMessage("Every argument set must be valid JSON.");
    }
}

public sealed class StartConversationCommandValidator : AbstractValidator<StartConversationCommand>
{
    public StartConversationCommandValidator()
    {
        RuleFor(x => x.AgentId).NotEmpty();
        RuleFor(x => x.Title).MaximumLength(300);
        RuleFor(x => x.ExternalReference).MaximumLength(200);
        RuleFor(x => x.SystemPrompt).MaximumLength(20_000);
    }
}

public sealed class PostMessageCommandValidator : AbstractValidator<PostMessageCommand>
{
    public PostMessageCommandValidator()
    {
        RuleFor(x => x.ConversationId).NotEmpty();
        RuleFor(x => x.Message).NotEmpty().MaximumLength(100_000);
        RuleFor(x => x.Capability).NotEmpty().MaximumLength(100);
    }
}

public sealed class IngestDocumentCommandValidator : AbstractValidator<IngestDocumentCommand>
{
    /// <summary>Upload ceiling. Raise alongside the API's multipart body limit.</summary>
    public const int MaxSizeBytes = 50 * 1024 * 1024;

    public IngestDocumentCommandValidator()
    {
        RuleFor(x => x.FileName).NotEmpty().MaximumLength(400);
        RuleFor(x => x.ContentType).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Content).NotEmpty().Must(c => c.Length <= MaxSizeBytes)
            .WithMessage($"The document may not exceed {MaxSizeBytes / (1024 * 1024)} MB.");
    }
}

public sealed class SearchDocumentsQueryValidator : AbstractValidator<SearchDocumentsQuery>
{
    public SearchDocumentsQueryValidator()
    {
        RuleFor(x => x.Query).NotEmpty().MaximumLength(4000);
        RuleFor(x => x.TopK).InclusiveBetween(1, 50);
        RuleFor(x => x.MinScore).InclusiveBetween(0d, 1d);
        RuleFor(x => x.VectorWeight).InclusiveBetween(0d, 1d);
    }
}

public sealed class CreateRoleCommandValidator : AbstractValidator<CreateRoleCommand>
{
    public CreateRoleCommandValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100).Matches(@"^[\w\-]+$")
            .WithMessage("A role name may contain only letters, digits, underscores and hyphens.");
        RuleFor(x => x.Description).MaximumLength(500);
        RuleFor(x => x.Permissions).NotNull();
    }
}

public sealed class AssignRoleCommandValidator : AbstractValidator<AssignRoleCommand>
{
    public AssignRoleCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.RoleName).NotEmpty().MaximumLength(100);
    }
}

public sealed class ListAgentsQueryValidator : AbstractValidator<ListAgentsQuery>
{
    public ListAgentsQueryValidator()
    {
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PageSize).InclusiveBetween(1, SharedKernel.Paging.PageRequest.MaxPageSize);
        RuleFor(x => x.Search).MaximumLength(200);
    }
}
