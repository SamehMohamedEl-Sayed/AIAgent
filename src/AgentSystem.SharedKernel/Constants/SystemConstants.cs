namespace AgentSystem.SharedKernel.Constants;

/// <summary>
/// Canonical permission strings. A permission is the atom the authorisation
/// system evaluates; roles are simply named bundles of these.
/// Add a new capability here first, then reference it from
/// <see cref="Roles"/> defaults and from <c>[RequiresPermission]</c> attributes.
/// </summary>
public static class Permissions
{
    // Agent lifecycle
    public const string CreateAgent = "agent.create";
    public const string UpdateAgent = "agent.update";
    public const string DeleteAgent = "agent.delete";
    public const string ViewAgent = "agent.view";
    public const string ExecuteAgent = "agent.execute";
    public const string ManageAgentLifecycle = "agent.lifecycle";

    // Data
    public const string ViewData = "data.view";
    public const string ExportData = "data.export";
    public const string ImportData = "data.import";
    public const string ViewSensitiveData = "data.view_sensitive";
    public const string DeleteData = "data.delete";

    // Conversations and documents
    public const string ViewConversation = "conversation.view";
    public const string CreateConversation = "conversation.create";
    public const string IngestDocument = "document.ingest";
    public const string SearchDocument = "document.search";

    // Wakala (contracts)
    public const string CreateContract = "wakala.contract.create";
    public const string ReviewContract = "wakala.contract.review";
    public const string UpdateContractStatus = "wakala.contract.update_status";
    public const string GenerateReport = "wakala.report.generate";
    public const string ViewAuditTrail = "wakala.audit.view";

    // Support
    public const string HandleInquiry = "support.inquiry.handle";
    public const string EscalateTicket = "support.ticket.escalate";
    public const string ResolveTicket = "support.ticket.resolve";

    // Administration
    public const string ManageUsers = "admin.users.manage";
    public const string ManageRoles = "admin.roles.manage";
    public const string ConfigureSystem = "admin.system.configure";
    public const string ManageWebhooks = "admin.webhooks.manage";
    public const string ManageApiKeys = "admin.apikeys.manage";
    public const string ViewTelemetry = "admin.telemetry.view";

    public static IReadOnlyList<string> All { get; } = typeof(Permissions)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .OrderBy(p => p, StringComparer.Ordinal)
        .ToArray();
}

/// <summary>
/// Built-in role names and their default permission bundles.
/// Custom roles are stored in the database; these are the ones seeded on first run.
/// </summary>
public static class Roles
{
    public const string Admin = "Admin";
    public const string Manager = "Manager";
    public const string Auditor = "Auditor";
    public const string SeniorAgent = "SeniorAgent";
    public const string Agent = "Agent";
    public const string User = "User";
    public const string Viewer = "Viewer";

    /// <summary>
    /// Role hierarchy: key inherits every permission of the listed roles,
    /// transitively. Changing this changes effective permissions immediately
    /// (no re-seeding required) because inheritance is resolved at evaluation time.
    /// </summary>
    public static IReadOnlyDictionary<string, string[]> Hierarchy { get; } = new Dictionary<string, string[]>
    {
        [Admin] = [Manager],
        [Manager] = [SeniorAgent, Auditor],
        [SeniorAgent] = [Agent],
        [Agent] = [User],
        [User] = [Viewer],
        [Auditor] = [Viewer],
        [Viewer] = []
    };

    public static IReadOnlyDictionary<string, string[]> DefaultPermissions { get; } = new Dictionary<string, string[]>
    {
        [Admin] = [.. Permissions.All],
        [Manager] =
        [
            Permissions.CreateAgent, Permissions.UpdateAgent, Permissions.ViewAgent, Permissions.ExecuteAgent,
            Permissions.ManageAgentLifecycle, Permissions.ViewData, Permissions.ExportData, Permissions.ImportData,
            Permissions.ViewSensitiveData, Permissions.ViewConversation, Permissions.CreateConversation,
            Permissions.IngestDocument, Permissions.SearchDocument, Permissions.CreateContract,
            Permissions.ReviewContract, Permissions.GenerateReport, Permissions.ViewAuditTrail,
            Permissions.HandleInquiry, Permissions.EscalateTicket, Permissions.ResolveTicket,
            Permissions.ViewTelemetry
        ],
        [Auditor] =
        [
            Permissions.ViewAgent, Permissions.ViewData, Permissions.ReviewContract,
            Permissions.ViewAuditTrail, Permissions.ViewConversation, Permissions.ExportData
        ],
        [SeniorAgent] =
        [
            Permissions.ViewAgent, Permissions.ExecuteAgent, Permissions.ViewData, Permissions.SearchDocument,
            Permissions.HandleInquiry, Permissions.EscalateTicket, Permissions.ResolveTicket,
            Permissions.CreateConversation, Permissions.ViewConversation, Permissions.GenerateReport
        ],
        [Agent] =
        [
            Permissions.ViewAgent, Permissions.ExecuteAgent, Permissions.ViewData, Permissions.SearchDocument,
            Permissions.HandleInquiry, Permissions.EscalateTicket,
            Permissions.CreateConversation, Permissions.ViewConversation, Permissions.GenerateReport
        ],
        [User] =
        [
            Permissions.ViewAgent, Permissions.ExecuteAgent, Permissions.HandleInquiry,
            Permissions.CreateConversation, Permissions.ViewConversation, Permissions.SearchDocument
        ],
        [Viewer] = [Permissions.ViewAgent, Permissions.ViewConversation]
    };
}

/// <summary>Named ASP.NET Core authorisation policies registered at startup.</summary>
public static class Policies
{
    public const string RequireAdmin = "RequireAdmin";
    public const string RequireManager = "RequireManager";
    public const string RequireAuthenticated = "RequireAuthenticated";
    public const string CanExecuteAgents = "CanExecuteAgents";
    public const string CanConfigureSystem = "CanConfigureSystem";
    public const string PermissionPolicyPrefix = "perm:";
}

/// <summary>Custom claim types issued in access tokens.</summary>
public static class AppClaimTypes
{
    public const string UserId = "sub";
    public const string TenantId = "tenant_id";
    public const string Permission = "permission";
    public const string Role = "role";
    public const string ApiKeyId = "api_key_id";
    public const string CorrelationId = "correlation_id";
}

/// <summary>HTTP headers understood by the API surface.</summary>
public static class HttpHeaders
{
    public const string CorrelationId = "X-Correlation-Id";
    public const string TenantId = "X-Tenant-Id";
    public const string ApiKey = "X-Api-Key";
    public const string WebhookSignature = "X-AgentSystem-Signature";
    public const string WebhookTimestamp = "X-AgentSystem-Timestamp";
    public const string WebhookEvent = "X-AgentSystem-Event";
    public const string RateLimitRemaining = "X-RateLimit-Remaining";
    public const string RateLimitLimit = "X-RateLimit-Limit";
    public const string RateLimitReset = "X-RateLimit-Reset";
    public const string IdempotencyKey = "Idempotency-Key";
}

/// <summary>
/// Cache key builders. Keeping them in one place makes targeted invalidation
/// possible - see the cache invalidation section of the performance guide.
/// </summary>
public static class CacheKeys
{
    public const string GlobalPrefix = "agentsystem";

    public static string Agent(Guid agentId) => $"{GlobalPrefix}:agent:{agentId}";
    public static string AgentList(Guid tenantId) => $"{GlobalPrefix}:agents:{tenantId}";
    public static string UserPermissions(Guid userId) => $"{GlobalPrefix}:perm:{userId}";
    public static string AiResponse(string hash) => $"{GlobalPrefix}:ai:{hash}";
    public static string ProviderModels(string provider) => $"{GlobalPrefix}:models:{provider}";
    public static string RateLimit(string scope, string key) => $"{GlobalPrefix}:rl:{scope}:{key}";

    /// <summary>Prefix used to evict every entry belonging to a tenant at once.</summary>
    public static string TenantPrefix(Guid tenantId) => $"{GlobalPrefix}:t:{tenantId}:";
}

/// <summary>Names used for OpenTelemetry sources and meters.</summary>
public static class Telemetry
{
    public const string ActivitySourceName = "AgentSystem";
    public const string MeterName = "AgentSystem";
    public const string ServiceName = "agentsystem-api";
}
