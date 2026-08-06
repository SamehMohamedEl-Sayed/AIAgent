using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace AgentSystem.Infrastructure.Persistence;

/// <summary>
/// Used by the <c>dotnet ef</c> tooling, which needs to construct a context
/// without starting the web host.
///
/// The provider and connection string come from environment variables so
/// <c>scripts/database/manage-migrations.ps1</c> can target either SQL Server
/// or SQLite without editing code.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
{
    public ApplicationDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var provider = configuration["Infrastructure:DatabaseProvider"] ?? "Sqlite";
        var connectionString = configuration.GetConnectionString("Default") ?? "Data Source=agentsystem-design.db";

        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();

        switch (provider.ToLowerInvariant())
        {
            case "sqlserver":
                builder.UseSqlServer(connectionString, sql =>
                    sql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName));
                break;

            default:
                builder.UseSqlite(connectionString, sqlite =>
                    sqlite.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName));
                break;
        }

        // No tenant context at design time; the global filter resolves to
        // "no tenant", which is correct for schema operations.
        return new ApplicationDbContext(builder.Options);
    }
}
