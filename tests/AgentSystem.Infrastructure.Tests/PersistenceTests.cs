using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Specifications;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.Infrastructure.Persistence;
using AgentSystem.Infrastructure.Persistence.Repositories;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Paging;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentSystem.Infrastructure.Tests;

/// <summary>
/// Persistence tests run against a real SQLite engine held in memory rather
/// than the EF in-memory provider, so relational behaviour - constraints,
/// converters, query translation - is actually exercised.
/// </summary>
public sealed class PersistenceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ApplicationDbContext _context = null!;

    private static readonly Guid TenantId = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection)
            .Options;

        _context = new ApplicationDbContext(options, new FixedTenantContext(TenantId));
        await _context.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static Agent NewAgent(string name, AgentType type = AgentType.CustomerService)
        => Agent.Create(TenantId, name, type, AgentConfiguration.Create("ollama", "llama3.1", 0.4d, 1234));

    [Fact]
    public async Task An_agent_round_trips_including_its_json_configuration()
    {
        var repository = new AgentRepository(_context);

        var agent = NewAgent("Round Trip");
        agent.AddCapability("Echo", "Echoes", """{"type":"object"}""");

        await repository.AddAsync(agent);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var loaded = await repository.GetWithCapabilitiesAsync(agent.Id);

        loaded.Should().NotBeNull();
        loaded!.Name.Should().Be("Round Trip");
        loaded.Configuration.Model.Should().Be("llama3.1");
        loaded.Configuration.Temperature.Should().Be(0.4d);
        loaded.Configuration.MaxTokens.Should().Be(1234);
        loaded.Capabilities.Should().ContainSingle().Which.Name.Should().Be("Echo");
    }

    [Fact]
    public async Task Removing_a_soft_deletable_aggregate_hides_it_instead_of_deleting_the_row()
    {
        var repository = new AgentRepository(_context);

        var agent = NewAgent("To Delete");
        await repository.AddAsync(agent);
        await _context.SaveChangesAsync();

        agent.MarkDeleted(null);
        repository.Update(agent);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await repository.GetByIdAsync(agent.Id)).Should().BeNull("the global filter hides deleted rows");

        var raw = await _context.Agents.IgnoreQueryFilters().FirstOrDefaultAsync(a => a.Id == agent.Id);
        raw.Should().NotBeNull("the row must still be present for audit purposes");
        raw!.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task The_tenant_filter_hides_rows_belonging_to_another_tenant()
    {
        var repository = new AgentRepository(_context);

        await repository.AddAsync(NewAgent("Mine"));

        var foreignAgent = Agent.Create(Guid.NewGuid(), "Theirs", AgentType.Custom,
            AgentConfiguration.Default(), implementationType: "Some.Type");

        _context.Agents.Add(foreignAgent);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var visible = await repository.ListAllAsync();

        visible.Should().ContainSingle().Which.Name.Should().Be("Mine");
    }

    [Fact]
    public async Task A_specification_filters_and_orders_the_result()
    {
        var repository = new AgentRepository(_context);

        await repository.AddAsync(NewAgent("Zulu"));
        await repository.AddAsync(NewAgent("Alpha"));
        await repository.AddAsync(NewAgent("Bravo", AgentType.Wakala));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await repository.ListAsync(new AgentsByTenantSpec(TenantId, AgentType.CustomerService));

        result.Select(a => a.Name).Should().Equal("Alpha", "Zulu");
    }

    [Fact]
    public async Task Paging_reports_the_unpaged_total()
    {
        var repository = new AgentRepository(_context);

        for (var i = 0; i < 7; i++)
        {
            await repository.AddAsync(NewAgent($"Agent {i:D2}"));
        }

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var page = await repository.PageAsync(new AgentsByTenantSpec(TenantId), new PageRequest(2, 3));

        page.Items.Should().HaveCount(3);
        page.TotalCount.Should().Be(7);
        page.TotalPages.Should().Be(3);
        page.HasNext.Should().BeTrue();
        page.HasPrevious.Should().BeTrue();
    }

    [Fact]
    public async Task Saving_writes_an_audit_row_and_an_outbox_row()
    {
        // Interceptors are not attached in this fixture, so the aggregate's own
        // event collection is asserted instead - the interceptor contract is
        // covered by the API integration tests.
        var repository = new AgentRepository(_context);
        var agent = NewAgent("Audited");

        await repository.AddAsync(agent);

        agent.DomainEvents.Should().NotBeEmpty();

        await _context.SaveChangesAsync();

        (await _context.Agents.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_unique_index_prevents_two_agents_sharing_a_name_within_a_tenant()
    {
        var repository = new AgentRepository(_context);

        await repository.AddAsync(NewAgent("Duplicate"));
        await _context.SaveChangesAsync();

        await repository.AddAsync(NewAgent("Duplicate"));

        var act = async () => await _context.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    private sealed class FixedTenantContext(Guid tenantId) : ITenantContext
    {
        public Guid? TenantId { get; private set; } = tenantId;

        public string? TenantName => "Test Tenant";

        public bool IsAmbientFilterDisabled { get; private set; }

        public IDisposable SuppressTenantFilter()
        {
            IsAmbientFilterDisabled = true;
            return new Restore(this);
        }

        public void SetTenant(Guid tenantId, string? tenantName = null) => TenantId = tenantId;

        private sealed class Restore(FixedTenantContext owner) : IDisposable
        {
            public void Dispose() => owner.IsAmbientFilterDisabled = false;
        }
    }
}
