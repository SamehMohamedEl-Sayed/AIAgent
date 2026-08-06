using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Tenancy;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Infrastructure.Persistence;

/// <summary>
/// Creates the minimum viable dataset on an empty database: a default tenant,
/// the built-in roles, an administrator, and one agent of each shipped type.
///
/// Every step is idempotent, so this is safe to run on every start.
/// </summary>
public sealed class DatabaseSeeder
{
    /// <summary>Fixed id so seeded data is stable across environments.</summary>
    public static readonly Guid DefaultTenantId = new("11111111-1111-1111-1111-111111111111");

    private readonly ApplicationDbContext _context;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ILogger<DatabaseSeeder> _logger;

    public DatabaseSeeder(ApplicationDbContext context, IPasswordHasher passwordHasher, ILogger<DatabaseSeeder> logger)
    {
        _context = context;
        _passwordHasher = passwordHasher;
        _logger = logger;
    }

    public async Task SeedAsync(string adminEmail, string adminPassword, CancellationToken cancellationToken = default)
    {
        var tenant = await SeedTenantAsync(cancellationToken).ConfigureAwait(false);
        await SeedRolesAsync(tenant.Id, cancellationToken).ConfigureAwait(false);
        await SeedAdministratorAsync(tenant.Id, adminEmail, adminPassword, cancellationToken).ConfigureAwait(false);
        await SeedAgentsAsync(tenant.Id, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Database seeding complete for tenant {TenantId}", tenant.Id);
    }

    private async Task<Tenant> SeedTenantAsync(CancellationToken cancellationToken)
    {
        var existing = await _context.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == DefaultTenantId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return existing;
        }

        var tenant = Tenant.Create("Default Tenant", "default", rateLimitPerMinute: 600);

        // Force the well-known id so seeded references stay valid.
        _context.Entry(tenant).Property(t => t.Id).CurrentValue = DefaultTenantId;

        _context.Tenants.Add(tenant);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Seeded default tenant {TenantId}", DefaultTenantId);
        return tenant;
    }

    private async Task SeedRolesAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var existing = await _context.Roles
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId)
            .Select(r => r.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var missing = Roles.DefaultPermissions
            .Where(pair => !existing.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .Select(pair => Role.Create(
                tenantId,
                pair.Key,
                pair.Value,
                $"Built-in {pair.Key} role.",
                Roles.Hierarchy.GetValueOrDefault(pair.Key)?.FirstOrDefault(),
                isSystemRole: true))
            .ToArray();

        if (missing.Length == 0)
        {
            return;
        }

        _context.Roles.AddRange(missing);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Seeded {Count} built-in role(s)", missing.Length);
    }

    private async Task SeedAdministratorAsync(Guid tenantId, string email, string password, CancellationToken cancellationToken)
    {
        var normalised = email.Trim().ToLowerInvariant();

        // The whole value object is compared so EF applies the value converter;
        // reaching into u.Email.Value would not translate.
        var target = Email.Create(normalised);

        var exists = await _context.Users
            .IgnoreQueryFilters()
            .AnyAsync(u => u.Email == target, cancellationToken)
            .ConfigureAwait(false);

        if (exists)
        {
            return;
        }

        var user = User.Register(tenantId, target, "System Administrator", _passwordHasher.Hash(password));
        user.ConfirmEmail();

        var adminRole = await _context.Roles
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.Name == Roles.Admin, cancellationToken)
            .ConfigureAwait(false);

        if (adminRole is not null)
        {
            user.AssignRole(adminRole.Id, adminRole.Name);
        }

        _context.Users.Add(user);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogWarning(
            "Seeded administrator {Email}. Change this password immediately in any non-development environment.",
            normalised);
    }

    private async Task SeedAgentsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var existing = await _context.Agents
            .IgnoreQueryFilters()
            .Where(a => a.TenantId == tenantId)
            .Select(a => a.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var agents = new List<Agent>();

        if (!existing.Contains("Wakala Specialist", StringComparer.OrdinalIgnoreCase))
        {
            var wakala = Agent.Create(
                tenantId,
                "Wakala Specialist",
                AgentType.Wakala,
                AgentConfiguration.Create(
                    "ollama", "llama3.1",
                    temperature: 0.1d,
                    maxTokens: 4096,
                    systemPrompt: "You are a Wakala contract specialist. Be precise with figures and cite the contract reference."),
                "Creates, reviews and reports on Wakala agency contracts.",
                requiredPermissions: [Permissions.ExecuteAgent]);

            agents.Add(wakala);
        }

        if (!existing.Contains("Customer Support", StringComparer.OrdinalIgnoreCase))
        {
            var support = Agent.Create(
                tenantId,
                "Customer Support",
                AgentType.CustomerService,
                AgentConfiguration.Create(
                    "ollama", "llama3.1",
                    temperature: 0.3d,
                    maxTokens: 2048,
                    memoryWindow: 30),
                "Answers customer questions from the knowledge base and manages tickets.",
                requiredPermissions: [Permissions.ExecuteAgent]);

            agents.Add(support);
        }

        if (!existing.Contains("General Assistant", StringComparer.OrdinalIgnoreCase))
        {
            // A configuration-driven agent: its capability is declared as data,
            // demonstrating the no-code path.
            var generic = Agent.Create(
                tenantId,
                "General Assistant",
                AgentType.Custom,
                AgentConfiguration.Create(
                    "ollama", "llama3.1",
                    temperature: 0.5d,
                    extra: new Dictionary<string, object?>
                    {
                        ["capabilities"] = new[]
                        {
                            new
                            {
                                name = "Summarise",
                                description = "Summarises supplied text into bullet points.",
                                promptTemplate = "Summarise the following into at most {{maxPoints}} bullet points:\n\n{{text}}",
                                inputSchema = """{"type":"object","required":["text"],"properties":{"text":{"type":"string"},"maxPoints":{"type":"number"}}}""",
                                requiredPermissions = new[] { Permissions.ExecuteAgent },
                                cacheable = true,
                                cacheSeconds = 600
                            }
                        }
                    }),
                "Configuration-driven assistant with declarative capabilities.",
                implementationType: "AgentSystem.Application.Agents.Implementations.GenericAgent",
                requiredPermissions: [Permissions.ExecuteAgent]);

            agents.Add(generic);
        }

        if (agents.Count == 0)
        {
            return;
        }

        _context.Agents.AddRange(agents);
        await _context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Seeded {Count} agent(s)", agents.Count);
    }
}

