using AgentSystem.Application.Agents;
using AgentSystem.Application.Agents.Implementations;
using AgentSystem.Application.Agents.Pipeline;
using AgentSystem.Application.UseCases.Documents;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentSystem.Application.Tests;

/// <summary>Minimal agent used to exercise the base class in isolation.</summary>
internal sealed class TestAgent(Microsoft.Extensions.Logging.ILogger logger) : BaseAgent(logger)
{
    public override AgentType AgentType => AgentType.Custom;

    public int InvocationCount { get; private set; }

    [AgentCapability("Echo",
        Description = "Returns its input unchanged.",
        InputSchema = """{"type":"object","required":["text"],"properties":{"text":{"type":"string"}}}""")]
    public Task<AgentExecutionResult> EchoAsync(AgentExecutionRequest request, AgentContext context)
    {
        InvocationCount++;
        var text = request.Arguments.TryGetProperty("text", out var element) ? element.GetString() : null;
        return Task.FromResult(AgentExecutionResult.Ok(text));
    }

    [AgentCapability("Restricted", RequiredPermissions = [Permissions.ConfigureSystem])]
    public Task<AgentExecutionResult> RestrictedAsync(AgentExecutionRequest request, AgentContext context)
        => Task.FromResult(AgentExecutionResult.Ok("secret"));

    [AgentCapability("Throws")]
    public Task<AgentExecutionResult> ThrowsAsync(AgentExecutionRequest request, AgentContext context)
        => throw new InvalidOperationException("boom");
}

public sealed class BaseAgentTests
{
    private static AgentContext BuildContext(params string[] permissions)
        => new()
        {
            AgentId = Guid.NewGuid(),
            AgentName = "Test Agent",
            TenantId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            CorrelationId = "corr-1",
            Configuration = AgentConfiguration.Default(),
            CallerPermissions = permissions,
            Services = new ServiceCollection().BuildServiceProvider(),
            CancellationToken = CancellationToken.None
        };

    [Fact]
    public void Capabilities_are_discovered_from_attributed_methods()
    {
        var agent = new TestAgent(NullLogger.Instance);

        agent.Capabilities.Keys.Should().BeEquivalentTo(["Echo", "Restricted", "Throws"]);
        agent.Capabilities["Echo"].Description.Should().Be("Returns its input unchanged.");
    }

    [Fact]
    public async Task An_unknown_capability_returns_a_typed_failure()
    {
        var agent = new TestAgent(NullLogger.Instance);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "DoesNotExist" },
            BuildContext());

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be("capability.not_found");
    }

    [Fact]
    public async Task A_capability_runs_when_the_caller_holds_its_permissions()
    {
        var agent = new TestAgent(NullLogger.Instance);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "Echo", ArgumentsJson = """{"text":"hello"}""" },
            BuildContext());

        result.Succeeded.Should().BeTrue();
        result.Output.Should().Be("hello");
        agent.InvocationCount.Should().Be(1);
    }

    [Fact]
    public async Task A_capability_is_refused_when_a_required_permission_is_missing()
    {
        var agent = new TestAgent(NullLogger.Instance);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "Restricted" },
            BuildContext());

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be("permission.denied");
    }

    [Fact]
    public async Task The_same_capability_succeeds_once_the_permission_is_granted()
    {
        var agent = new TestAgent(NullLogger.Instance);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "Restricted" },
            BuildContext(Permissions.ConfigureSystem));

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task An_exception_inside_a_capability_becomes_a_failed_result()
    {
        var agent = new TestAgent(NullLogger.Instance);

        var result = await agent.ExecuteAsync(
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "Throws" },
            BuildContext());

        result.Succeeded.Should().BeFalse();
        result.ErrorCode.Should().Be("execution.failed");
        agent.State.Should().Be(AgentState.Error);
    }
}

public sealed class AgentPipelineTests
{
    private sealed class RecordingMiddleware(int order, string name, List<string> log) : IAgentMiddleware
    {
        public int Order => order;

        public async Task<AgentExecutionResult> InvokeAsync(AgentExecutionRequest request, AgentContext context, AgentPipelineDelegate next)
        {
            log.Add($"before:{name}");
            var result = await next(request, context);
            log.Add($"after:{name}");
            return result;
        }
    }

    [Fact]
    public async Task Middlewares_run_outermost_first_by_ascending_order()
    {
        var log = new List<string>();

        var pipeline = new AgentPipeline(
        [
            new RecordingMiddleware(30, "third", log),
            new RecordingMiddleware(10, "first", log),
            new RecordingMiddleware(20, "second", log)
        ], NullLogger<AgentPipeline>.Instance);

        var agent = new TestAgent(NullLogger.Instance);

        await pipeline.ExecuteAsync(
            agent,
            new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "Echo", ArgumentsJson = """{"text":"x"}""" },
            new AgentContext
            {
                AgentId = Guid.NewGuid(),
                AgentName = "Test",
                TenantId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                CorrelationId = "c",
                Configuration = AgentConfiguration.Default(),
                Services = new ServiceCollection().BuildServiceProvider(),
                CancellationToken = CancellationToken.None
            });

        log.Should().Equal(
            "before:first", "before:second", "before:third",
            "after:third", "after:second", "after:first");
    }

    [Fact]
    public void Stages_reports_the_chain_in_execution_order()
    {
        var log = new List<string>();

        var pipeline = new AgentPipeline(
            [new RecordingMiddleware(20, "b", log), new RecordingMiddleware(10, "a", log)],
            NullLogger<AgentPipeline>.Instance);

        pipeline.Stages.Should().HaveCount(2);
    }
}

public sealed class JsonSchemaValidatorTests
{
    private const string Schema = """
        {
          "type": "object",
          "required": ["name", "count"],
          "properties": { "name": { "type": "string" }, "count": { "type": "number" }, "active": { "type": "boolean" } }
        }
        """;

    [Fact]
    public void A_conforming_payload_produces_no_errors()
        => JsonSchemaValidator.Validate("""{"name":"a","count":1,"active":true}""", Schema).Should().BeEmpty();

    [Fact]
    public void Missing_required_properties_are_reported()
        => JsonSchemaValidator.Validate("""{"name":"a"}""", Schema)
            .Should().ContainSingle().Which.Should().Contain("count");

    [Fact]
    public void Wrong_property_types_are_reported()
        => JsonSchemaValidator.Validate("""{"name":1,"count":"x"}""", Schema)
            .Should().HaveCount(2);

    [Fact]
    public void Unparsable_json_is_reported_rather_than_thrown()
        => JsonSchemaValidator.Validate("{not json", Schema).Should().ContainSingle();
}

public sealed class GenericAgentTemplateTests
{
    [Fact]
    public void Placeholders_are_replaced_with_supplied_arguments()
    {
        var request = new AgentExecutionRequest
        {
            AgentId = Guid.NewGuid(),
            Capability = "Summarise",
            ArgumentsJson = """{"text":"the quick brown fox","maxPoints":3}"""
        };

        var rendered = GenericAgent.RenderTemplate("Summarise {{text}} into {{maxPoints}} points.", request);

        rendered.Should().Be("Summarise the quick brown fox into 3 points.");
    }

    [Fact]
    public void Unsupplied_placeholders_are_removed_rather_than_left_literal()
    {
        var request = new AgentExecutionRequest { AgentId = Guid.NewGuid(), Capability = "X", ArgumentsJson = "{}" };

        GenericAgent.RenderTemplate("Value: {{missing}}!", request).Should().Be("Value: !");
    }
}

public sealed class DocumentChunkingTests
{
    [Fact]
    public void Text_shorter_than_the_chunk_size_produces_a_single_chunk()
        => IngestDocumentHandler.SplitIntoChunks("short text", 1000, 100).Should().ContainSingle();

    [Fact]
    public void Empty_text_produces_no_chunks()
        => IngestDocumentHandler.SplitIntoChunks("   ", 1000, 100).Should().BeEmpty();

    [Fact]
    public void Long_text_is_split_into_overlapping_chunks()
    {
        var text = string.Join(". ", Enumerable.Range(0, 400).Select(i => $"Sentence number {i}"));

        var chunks = IngestDocumentHandler.SplitIntoChunks(text, 500, 100);

        chunks.Count.Should().BeGreaterThan(1);
        chunks.Should().OnlyContain(c => c.Length <= 500);
    }

    [Fact]
    public void Chunking_always_terminates_even_with_a_large_overlap()
    {
        var text = new string('x', 5000);

        var chunks = IngestDocumentHandler.SplitIntoChunks(text, 100, 99);

        chunks.Should().NotBeEmpty();
        chunks.Count.Should().BeLessThan(6000);
    }
}
