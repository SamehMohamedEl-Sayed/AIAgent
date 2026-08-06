using System.Net;
using System.Net.Http.Json;
using AgentSystem.API.Controllers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentSystem.API.Tests;

/// <summary>
/// Boots the real application with an in-memory database and no background
/// workers, so the whole request pipeline - routing, authentication,
/// authorisation, problem-details handling - is exercised end to end.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    /// <summary>Credentials the seeder creates for these tests.</summary>
    public const string AdminEmail = "admin@test.local";

    public const string AdminPassword = "IntegrationTest!123";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // A dedicated environment name keeps appsettings.Development.json - which
        // selects SQLite - out of the picture. Settings are applied with
        // UseSetting so they are present before service registration reads them,
        // which ConfigureAppConfiguration cannot guarantee.
        builder.UseEnvironment("Testing");

        var settings = new Dictionary<string, string>
        {
            ["Infrastructure:DatabaseProvider"] = "InMemory",
            ["Infrastructure:EnableBackgroundWorkers"] = "false",
            ["Infrastructure:EnableTelemetry"] = "false",
            ["Infrastructure:SeedOnStartup"] = "true",
            ["Infrastructure:MigrateOnStartup"] = "false",
            ["Infrastructure:RedisConnectionString"] = string.Empty,
            ["Security:Jwt:SigningKey"] = "integration-test-signing-key-at-least-32-bytes",
            ["Security:Jwt:Issuer"] = "agentsystem",
            ["Security:Jwt:Audience"] = "agentsystem-api",
            ["Security:Jwt:AllowHttp"] = "true",
            ["Security:EncryptionKey"] = Convert.ToBase64String(new byte[32]),
            ["Seed:AdminEmail"] = AdminEmail,
            ["Seed:AdminPassword"] = AdminPassword,
            ["AI:DefaultProvider"] = "ollama",
            ["AI:Providers:ollama:Kind"] = "Ollama",
            ["AI:Providers:ollama:Enabled"] = "true",
            ["AI:Providers:ollama:BaseUrl"] = "http://localhost:11434",
            ["AI:Providers:ollama:IsLocal"] = "true",
            ["VectorStore:Provider"] = "InMemory",
            ["MessageBus:Provider"] = "InMemory"
        };

        foreach (var setting in settings)
        {
            builder.UseSetting(setting.Key, setting.Value);
        }
    }
}

public sealed class ApiSmokeTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public ApiSmokeTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Liveness_reports_healthy_without_touching_dependencies()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Healthy");
    }

    [Fact]
    public async Task The_health_endpoint_returns_a_json_report()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health");

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        (await response.Content.ReadAsStringAsync()).Should().Contain("checks");
    }

    [Fact]
    public async Task An_unauthenticated_request_to_a_protected_endpoint_is_refused()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/v1/agents");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Login_with_the_wrong_password_is_refused_without_revealing_which_field_failed()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = ApiFactory.AdminEmail,
            password = "wrong-password"
        });

        await ShouldHaveStatusAsync(response, HttpStatusCode.Unauthorized);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("incorrect");
        body.Should().NotContain("password is wrong", "the response must not distinguish the failing field");
    }

    [Fact]
    public async Task Login_with_valid_credentials_issues_a_token()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = ApiFactory.AdminEmail,
            password = ApiFactory.AdminPassword
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var token = await response.Content.ReadFromJsonAsync<TokenResponse>();

        token.Should().NotBeNull();
        token!.AccessToken.Should().NotBeNullOrWhiteSpace();
        token.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task An_authenticated_administrator_can_list_agents()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.GetAsync("/api/v1/agents");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_seeded_agents_are_present()
    {
        var client = await CreateAuthenticatedClientAsync();

        var body = await client.GetStringAsync("/api/v1/agents");

        body.Should().Contain("Wakala Specialist");
        body.Should().Contain("Customer Support");
    }

    [Fact]
    public async Task Every_response_carries_a_correlation_id()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.Headers.Should().ContainKey("X-Correlation-Id");
    }

    [Fact]
    public async Task An_inbound_correlation_id_is_echoed_back_unchanged()
    {
        var client = _factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("X-Correlation-Id", "trace-me-123");

        var response = await client.SendAsync(request);

        response.Headers.GetValues("X-Correlation-Id").Should().Contain("trace-me-123");
    }

    [Fact]
    public async Task Security_headers_are_applied_to_every_response()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.Headers.Should().ContainKey("X-Content-Type-Options");
        response.Headers.Should().ContainKey("X-Frame-Options");
    }

    [Fact]
    public async Task A_validation_failure_returns_a_problem_details_body()
    {
        var client = await CreateAuthenticatedClientAsync();

        // An empty name violates the CreateAgentCommand validator.
        var response = await client.PostAsJsonAsync("/api/v1/agents", new { name = "", model = "llama3.1" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("validation");
    }

    [Fact]
    public async Task System_status_reports_the_pipeline_stages()
    {
        var client = await CreateAuthenticatedClientAsync();

        var response = await client.GetAsync("/api/v1/system/status");
        await ShouldHaveStatusAsync(response, HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync();

        body.Should().Contain("pipelineStages");
        body.Should().Contain("Middleware");
    }

    /// <summary>
    /// Asserts the status code and, on mismatch, includes the response body in
    /// the failure message - otherwise a 500 tells you nothing about its cause.
    /// </summary>
    private static async Task ShouldHaveStatusAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(expected, "the server responded with: {0}", body);
    }

    private async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            email = ApiFactory.AdminEmail,
            password = ApiFactory.AdminPassword
        });

        var token = await response.Content.ReadFromJsonAsync<TokenResponse>();

        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token!.AccessToken);

        return client;
    }

    private sealed record TokenResponse(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);
}

