using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;

// Program assigns the static Serilog logger while it starts, so two hosts must
// not boot at the same time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AgentSystem.API.Tests;

/// <summary>
/// Covers the README quick start: a fresh clone, the Development settings and a
/// SQLite file that does not exist yet.
/// </summary>
public sealed class DevelopmentProfileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("agentsystem-").FullName;

    [Fact]
    public async Task A_first_run_creates_the_schema_and_the_seeded_administrator_can_sign_in()
    {
        await using var root = new WebApplicationFactory<Program>();
        await using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Default", $"Data Source={Path.Combine(_directory, "app.db")}");
            builder.UseSetting("AI:Offline:QueueConnectionString", $"Data Source={Path.Combine(_directory, "queue.db")}");
            builder.UseSetting("Infrastructure:EnableBackgroundWorkers", "false");
            builder.UseSetting("Infrastructure:EnableTelemetry", "false");
        });

        var response = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = "admin@agentsystem.local",
            password = "ChangeMe!123"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }
}
