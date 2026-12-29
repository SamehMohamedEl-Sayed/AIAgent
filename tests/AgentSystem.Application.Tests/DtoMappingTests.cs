using AgentSystem.Application.Agents;
using AgentSystem.Application.Common.Models;
using AgentSystem.Application.Mappings;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.ValueObjects;

namespace AgentSystem.Application.Tests;

/// <summary>
/// Pins the parts of the API contract that a mapping can silently break:
/// enums as names, flattened value objects and non-null collections.
/// </summary>
public sealed class DtoMappingTests
{
    [Fact]
    public void Agent_flattens_its_configuration_and_projects_enums_as_names()
    {
        var configuration = AgentConfiguration.Default();
        var agent = Agent.Create(
            Guid.NewGuid(),
            "Support",
            AgentType.CustomerService,
            configuration,
            "Answers customers",
            requiredPermissions: ["agents.execute"]);

        var dto = agent.ToDto();

        dto.Id.Should().Be(agent.Id);
        dto.TenantId.Should().Be(agent.TenantId);
        dto.Name.Should().Be("Support");
        dto.Description.Should().Be("Answers customers");
        dto.Type.Should().Be("CustomerService");
        dto.State.Should().Be("Idle");
        dto.IsEnabled.Should().BeTrue();
        dto.ProviderKey.Should().Be(configuration.ProviderKey);
        dto.Model.Should().Be(configuration.Model);
        dto.Temperature.Should().Be(configuration.Temperature);
        dto.MaxTokens.Should().Be(configuration.MaxTokens);
        dto.RequiredPermissions.Should().Equal("agents.execute");
        dto.Capabilities.Should().BeEmpty();
    }

    [Fact]
    public void Agent_summary_carries_the_list_view_fields()
    {
        var agent = Agent.Create(Guid.NewGuid(), "Support", AgentType.CustomerService, AgentConfiguration.Default());

        var dto = agent.ToSummaryDto();

        dto.Id.Should().Be(agent.Id);
        dto.Name.Should().Be("Support");
        dto.Type.Should().Be("CustomerService");
        dto.State.Should().Be("Idle");
        dto.SuccessRate.Should().Be(1d);
    }

    [Fact]
    public void Execution_result_flattens_usage_and_renames_the_structured_payload()
    {
        var result = new AgentExecutionResult
        {
            Succeeded = true,
            Output = "done",
            DataJson = """{"total":3}""",
            Usage = new TokenUsage(12, 34),
            DurationMs = 56,
            Citations = ["doc-1"]
        };

        var dto = result.ToDto();

        dto.Succeeded.Should().BeTrue();
        dto.Output.Should().Be("done");
        dto.Data.Should().Be("""{"total":3}""");
        dto.PromptTokens.Should().Be(12);
        dto.CompletionTokens.Should().Be(34);
        dto.DurationMs.Should().Be(56);
        dto.Citations.Should().Equal("doc-1");
    }

    [Fact]
    public void Execution_result_without_citations_maps_to_an_empty_list()
    {
        var dto = new AgentExecutionResult { Succeeded = true }.ToDto();

        dto.Citations.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void Role_keeps_its_parent_and_permissions()
    {
        var role = Role.Create(Guid.NewGuid(), "Operator", ["agents.read"], "Runs agents", "Viewer");

        var dto = role.ToDto();

        dto.Name.Should().Be("Operator");
        dto.Description.Should().Be("Runs agents");
        dto.ParentRoleName.Should().Be("Viewer");
        dto.IsSystemRole.Should().BeFalse();
        dto.Permissions.Should().Equal("agents.read");
    }
}
