using System.Text.Json;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Audit;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Tenancy;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AgentSystem.Infrastructure.Persistence.Configurations;

/// <summary>
/// Shared converters. Collections and configuration blobs are stored as JSON so
/// the schema stays stable while the payload evolves.
/// </summary>
internal static class Converters
{
    public static readonly System.Linq.Expressions.Expression<Func<List<string>, string>> ListToJson =
        v => JsonSerializer.Serialize(v, JsonDefaults.Options);

    public static ValueComparer<List<string>> StringListComparer { get; } = new(
        (a, b) => a != null && b != null && a.SequenceEqual(b),
        v => v.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
        v => v.ToList());

    public static ValueComparer<float[]> FloatArrayComparer { get; } = new(
        (a, b) => a != null && b != null && a.SequenceEqual(b),
        v => v.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
        v => v.ToArray());

    /// <summary>Maps a <c>List&lt;string&gt;</c> backing field to a JSON column.</summary>
    public static void JsonStringList<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        string propertyName,
        string columnName,
        int maxLength = 4000)
        where TEntity : class
    {
        builder.Property<List<string>>(propertyName)
            .HasColumnName(columnName)
            .HasMaxLength(maxLength)
            .HasConversion(
                v => JsonSerializer.Serialize(v, JsonDefaults.Options),
                v => JsonSerializer.Deserialize<List<string>>(v, JsonDefaults.Options) ?? new List<string>(),
                StringListComparer);
    }
}

public sealed class AgentConfiguration_ : IEntityTypeConfiguration<Agent>
{
    public void Configure(EntityTypeBuilder<Agent> builder)
    {
        builder.ToTable("Agents");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Name).HasMaxLength(200).IsRequired();
        builder.Property(a => a.Description).HasMaxLength(2000);
        builder.Property(a => a.Type).HasConversion<string>().HasMaxLength(50);
        builder.Property(a => a.State).HasConversion<string>().HasMaxLength(50);
        builder.Property(a => a.ImplementationType).HasMaxLength(500);
        builder.Property(a => a.RowVersion).IsRowVersion();

        // The whole configuration value object becomes one JSON column, so new
        // tuning keys never require a migration.
        builder.Property(a => a.Configuration)
            .HasColumnName("Configuration")
            
            .HasConversion(
                v => SerialiseConfiguration(v),
                v => DeserialiseConfiguration(v))
            .Metadata.SetValueComparer(new ValueComparer<Domain.ValueObjects.AgentConfiguration>(
                (a, b) => a != null && b != null && a.Equals(b),
                v => v.GetHashCode(),
                v => v));

        Converters.JsonStringList(builder, "_requiredPermissions", "RequiredPermissions");

        builder.HasMany(a => a.Capabilities).WithOne().HasForeignKey(c => c.AgentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(a => a.Executions).WithOne().HasForeignKey(e => e.AgentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(a => a.DataSources).WithOne().HasForeignKey(d => d.AgentId).OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(a => a.Capabilities).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(a => a.Executions).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(a => a.DataSources).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(a => new { a.TenantId, a.Name }).IsUnique().HasFilter(null);
        builder.HasIndex(a => new { a.TenantId, a.Type });
        builder.HasIndex(a => a.IsDeleted);
    }

    private static string SerialiseConfiguration(Domain.ValueObjects.AgentConfiguration configuration)
        => JsonSerializer.Serialize(new ConfigurationSnapshot
        {
            ProviderKey = configuration.ProviderKey,
            Model = configuration.Model,
            Temperature = configuration.Temperature,
            MaxTokens = configuration.MaxTokens,
            TimeoutSeconds = configuration.TimeoutSeconds,
            MaxRetries = configuration.MaxRetries,
            StreamingEnabled = configuration.StreamingEnabled,
            MemoryEnabled = configuration.MemoryEnabled,
            MemoryWindow = configuration.MemoryWindow,
            SystemPrompt = configuration.SystemPrompt,
            Extra = configuration.Extra.ToDictionary(p => p.Key, p => p.Value)
        }, JsonDefaults.Options);

    private static Domain.ValueObjects.AgentConfiguration DeserialiseConfiguration(string json)
    {
        var snapshot = JsonSerializer.Deserialize<ConfigurationSnapshot>(json, JsonDefaults.Options);

        return snapshot is null
            ? Domain.ValueObjects.AgentConfiguration.Default()
            : Domain.ValueObjects.AgentConfiguration.Create(
                snapshot.ProviderKey, snapshot.Model, snapshot.Temperature, snapshot.MaxTokens,
                snapshot.TimeoutSeconds, snapshot.MaxRetries, snapshot.StreamingEnabled,
                snapshot.MemoryEnabled, snapshot.MemoryWindow, snapshot.SystemPrompt, snapshot.Extra);
    }

    private sealed class ConfigurationSnapshot
    {
        public string ProviderKey { get; set; } = "ollama";
        public string Model { get; set; } = "llama3.1";
        public double Temperature { get; set; } = 0.2d;
        public int MaxTokens { get; set; } = 2048;
        public int TimeoutSeconds { get; set; } = 120;
        public int MaxRetries { get; set; } = 3;
        public bool StreamingEnabled { get; set; } = true;
        public bool MemoryEnabled { get; set; } = true;
        public int MemoryWindow { get; set; } = 20;
        public string? SystemPrompt { get; set; }
        public Dictionary<string, object?>? Extra { get; set; }
    }
}

public sealed class AgentCapabilityConfiguration : IEntityTypeConfiguration<AgentCapability>
{
    public void Configure(EntityTypeBuilder<AgentCapability> builder)
    {
        builder.ToTable("AgentCapabilities");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Name).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Description).HasMaxLength(1000);
        builder.Property(c => c.InputSchema).IsRequired();
        builder.Property(c => c.OutputSchema);
        Converters.JsonStringList(builder, "_requiredPermissions", "RequiredPermissions");
        builder.HasIndex(c => new { c.AgentId, c.Name }).IsUnique();
    }
}

public sealed class AgentDataSourceConfiguration : IEntityTypeConfiguration<AgentDataSource>
{
    public void Configure(EntityTypeBuilder<AgentDataSource> builder)
    {
        builder.ToTable("AgentDataSources");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Key).HasMaxLength(100).IsRequired();
        builder.Property(d => d.Kind).HasMaxLength(50).IsRequired();
        builder.Property(d => d.ConnectionRef).HasMaxLength(500).IsRequired();
        builder.HasIndex(d => new { d.AgentId, d.Key }).IsUnique();
    }
}

public sealed class AgentExecutionConfiguration : IEntityTypeConfiguration<AgentExecution>
{
    public void Configure(EntityTypeBuilder<AgentExecution> builder)
    {
        builder.ToTable("AgentExecutions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Capability).HasMaxLength(100).IsRequired();
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(e => e.Input);
        builder.Property(e => e.Output);
        builder.Property(e => e.ErrorCode).HasMaxLength(100);
        builder.Property(e => e.ErrorMessage).HasMaxLength(4000);
        builder.Property(e => e.CorrelationId).HasMaxLength(100).IsRequired();
        builder.Property(e => e.ProviderKey).HasMaxLength(50);
        builder.Property(e => e.Model).HasMaxLength(200);
        builder.Property(e => e.EstimatedCost).HasPrecision(18, 6);

        // Supports "recent executions for an agent" without a sort.
        builder.HasIndex(e => new { e.AgentId, e.StartedAt });
        builder.HasIndex(e => e.CorrelationId);
        builder.HasIndex(e => e.Status);
    }
}

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("Conversations");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Title).HasMaxLength(300).IsRequired();
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.LastSentiment).HasConversion<string?>().HasMaxLength(30);
        builder.Property(c => c.ExternalReference).HasMaxLength(200);
        builder.Property(c => c.EscalationReason).HasMaxLength(2000);
        builder.Property(c => c.RowVersion).IsRowVersion();

        builder.HasMany(c => c.Messages).WithOne().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Messages).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(c => new { c.TenantId, c.Status });
        builder.HasIndex(c => new { c.AgentId, c.LastMessageAt });
        builder.HasIndex(c => c.ExternalReference);
    }
}

public sealed class MessageConfiguration : IEntityTypeConfiguration<Message>
{
    public void Configure(EntityTypeBuilder<Message> builder)
    {
        builder.ToTable("Messages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(30);
        builder.Property(m => m.Content).IsRequired();
        builder.Property(m => m.ToolName).HasMaxLength(100);
        builder.Property(m => m.Metadata);
        builder.HasIndex(m => new { m.ConversationId, m.Sequence }).IsUnique();
    }
}

public sealed class DocumentConfiguration : IEntityTypeConfiguration<Document>
{
    public void Configure(EntityTypeBuilder<Document> builder)
    {
        builder.ToTable("Documents");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.FileName).HasMaxLength(400).IsRequired();
        builder.Property(d => d.ContentType).HasMaxLength(200).IsRequired();
        builder.Property(d => d.StorageKey).HasMaxLength(500).IsRequired();
        builder.Property(d => d.ContentHash).HasMaxLength(64).IsRequired();
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(d => d.FailureReason).HasMaxLength(2000);
        builder.Property(d => d.Language).HasMaxLength(20);
        builder.Property(d => d.RowVersion).IsRowVersion();

        Converters.JsonStringList(builder, "_tags", "Tags", 2000);

        builder.HasMany(d => d.Chunks).WithOne().HasForeignKey(c => c.DocumentId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(d => d.Chunks).UsePropertyAccessMode(PropertyAccessMode.Field);

        // Deduplicates re-uploads of identical content within a tenant.
        builder.HasIndex(d => new { d.TenantId, d.ContentHash });
        builder.HasIndex(d => d.Status);
    }
}

public sealed class DocumentChunkConfiguration : IEntityTypeConfiguration<DocumentChunk>
{
    public void Configure(EntityTypeBuilder<DocumentChunk> builder)
    {
        builder.ToTable("DocumentChunks");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Text).IsRequired();
        builder.Property(c => c.Section).HasMaxLength(300);

        // Embeddings are stored as JSON on relational providers. On PostgreSQL
        // the pgvector store keeps a native `vector` column alongside this table.
        builder.Property(c => c.Embedding)
            .HasColumnName("Embedding")
            
            .HasConversion(
                v => JsonSerializer.Serialize(v, JsonDefaults.Options),
                v => JsonSerializer.Deserialize<float[]>(v, JsonDefaults.Options) ?? Array.Empty<float>(),
                Converters.FloatArrayComparer);

        builder.HasIndex(c => new { c.DocumentId, c.Ordinal }).IsUnique();
    }
}

public sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("Users");
        builder.HasKey(u => u.Id);

        builder.Property(u => u.Email)
            .HasConversion(v => v.Value, v => Email.Create(v))
            .HasMaxLength(320)
            .IsRequired();

        builder.Property(u => u.Phone)
            .HasConversion(v => v == null ? null : v.Value, v => v == null ? null : PhoneNumber.Create(v))
            .HasMaxLength(20);

        builder.Property(u => u.DisplayName).HasMaxLength(200).IsRequired();
        builder.Property(u => u.PasswordHash).HasMaxLength(500).IsRequired();
        builder.Property(u => u.MfaSecret).HasMaxLength(500);
        builder.Property(u => u.RowVersion).IsRowVersion();

        Converters.JsonStringList(builder, "_directPermissions", "DirectPermissions");
        Converters.JsonStringList(builder, "_deniedPermissions", "DeniedPermissions");

        builder.HasMany(u => u.Roles).WithOne().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(u => u.Roles).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(u => u.Email).IsUnique();
        builder.HasIndex(u => new { u.TenantId, u.IsActive });
    }
}

public sealed class UserRoleConfiguration : IEntityTypeConfiguration<UserRole>
{
    public void Configure(EntityTypeBuilder<UserRole> builder)
    {
        builder.ToTable("UserRoles");
        builder.HasKey(r => r.Id);
        builder.HasIndex(r => new { r.UserId, r.RoleId }).IsUnique();
    }
}

public sealed class RoleConfiguration : IEntityTypeConfiguration<Role>
{
    public void Configure(EntityTypeBuilder<Role> builder)
    {
        builder.ToTable("Roles");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Name).HasMaxLength(100).IsRequired();
        builder.Property(r => r.Description).HasMaxLength(500);
        builder.Property(r => r.ParentRoleName).HasMaxLength(100);
        builder.Property(r => r.RowVersion).IsRowVersion();

        Converters.JsonStringList(builder, "_permissions", "Permissions", 8000);

        builder.HasIndex(r => new { r.TenantId, r.Name }).IsUnique();
    }
}

public sealed class ApiKeyConfiguration : IEntityTypeConfiguration<ApiKey>
{
    public void Configure(EntityTypeBuilder<ApiKey> builder)
    {
        builder.ToTable("ApiKeys");
        builder.HasKey(k => k.Id);
        builder.Property(k => k.Name).HasMaxLength(200).IsRequired();
        builder.Property(k => k.KeyPrefix).HasMaxLength(20).IsRequired();
        builder.Property(k => k.KeyHash).HasMaxLength(200).IsRequired();
        builder.Property(k => k.RevocationReason).HasMaxLength(500);
        builder.Property(k => k.RowVersion).IsRowVersion();

        Converters.JsonStringList(builder, "_scopes", "Scopes");

        // Lookup path on every API-key authenticated request.
        builder.HasIndex(k => k.KeyPrefix).IsUnique();
        builder.HasIndex(k => new { k.TenantId, k.IsRevoked });
    }
}

public sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.ToTable("Tenants");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Name).HasMaxLength(200).IsRequired();
        builder.Property(t => t.Slug).HasMaxLength(100).IsRequired();
        builder.Property(t => t.DefaultProviderKey).HasMaxLength(50);
        builder.Property(t => t.MonthlyTokenBudget).HasPrecision(18, 4);
        builder.Property(t => t.MonthToDateSpend).HasPrecision(18, 6);
        builder.Property(t => t.RowVersion).IsRowVersion();

        builder.Property<Dictionary<string, string>>("_settings")
            .HasColumnName("Settings")
            
            .HasConversion(
                v => JsonSerializer.Serialize(v, JsonDefaults.Options),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, JsonDefaults.Options) ?? new Dictionary<string, string>(),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => a != null && b != null && a.Count == b.Count && !a.Except(b).Any(),
                    v => v.Aggregate(0, (hash, pair) => HashCode.Combine(hash, pair.Key.GetHashCode(), pair.Value.GetHashCode())),
                    v => new Dictionary<string, string>(v)));

        builder.HasIndex(t => t.Slug).IsUnique();
    }
}

public sealed class WakalaContractConfiguration : IEntityTypeConfiguration<WakalaContract>
{
    public void Configure(EntityTypeBuilder<WakalaContract> builder)
    {
        builder.ToTable("WakalaContracts");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Reference).HasMaxLength(50).IsRequired();
        builder.Property(c => c.PrincipalName).HasMaxLength(300).IsRequired();
        builder.Property(c => c.AgentName).HasMaxLength(300).IsRequired();
        builder.Property(c => c.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.ExpectedProfitRate).HasPrecision(9, 4);
        builder.Property(c => c.AgencyFeeRate).HasPrecision(9, 4);
        builder.Property(c => c.DocumentStorageKey).HasMaxLength(500);
        builder.Property(c => c.ReviewNotes).HasMaxLength(4000);
        builder.Property(c => c.RowVersion).IsRowVersion();

        // Money is an owned type: two columns, no separate table.
        builder.OwnsOne(c => c.Principal, money =>
        {
            money.Property(m => m.Amount).HasColumnName("PrincipalAmount").HasPrecision(18, 4);
            money.Property(m => m.Currency).HasColumnName("PrincipalCurrency").HasMaxLength(3);
        });

        builder.OwnsOne(c => c.InvestedBalance, money =>
        {
            money.Property(m => m.Amount).HasColumnName("InvestedAmount").HasPrecision(18, 4);
            money.Property(m => m.Currency).HasColumnName("InvestedCurrency").HasMaxLength(3);
        });

        builder.OwnsOne(c => c.RealisedProfit, money =>
        {
            money.Property(m => m.Amount).HasColumnName("RealisedProfitAmount").HasPrecision(18, 4);
            money.Property(m => m.Currency).HasColumnName("RealisedProfitCurrency").HasMaxLength(3);
        });

        builder.HasMany(c => c.Terms).WithOne().HasForeignKey(t => t.ContractId).OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(c => c.Transactions).WithOne().HasForeignKey(t => t.ContractId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(c => c.Terms).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(c => c.Transactions).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(c => new { c.TenantId, c.Reference }).IsUnique();
        builder.HasIndex(c => new { c.TenantId, c.Status });
        builder.HasIndex(c => c.MaturityDate);
    }
}

public sealed class WakalaTermConfiguration : IEntityTypeConfiguration<WakalaTerm>
{
    public void Configure(EntityTypeBuilder<WakalaTerm> builder)
    {
        builder.ToTable("WakalaTerms");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Code).HasMaxLength(50).IsRequired();
        builder.Property(t => t.Text).HasMaxLength(4000).IsRequired();
        builder.Property(t => t.ValidationRule).HasMaxLength(500);
        builder.HasIndex(t => new { t.ContractId, t.Code }).IsUnique();
    }
}

public sealed class WakalaTransactionConfiguration : IEntityTypeConfiguration<WakalaTransaction>
{
    public void Configure(EntityTypeBuilder<WakalaTransaction> builder)
    {
        builder.ToTable("WakalaTransactions");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Type).HasConversion<string>().HasMaxLength(30);
        builder.Property(t => t.Note).HasMaxLength(1000);

        builder.OwnsOne(t => t.Amount, money =>
        {
            money.Property(m => m.Amount).HasColumnName("Amount").HasPrecision(18, 4);
            money.Property(m => m.Currency).HasColumnName("Currency").HasMaxLength(3);
        });

        builder.HasIndex(t => new { t.ContractId, t.ValueDate });
    }
}

public sealed class SupportTicketConfiguration : IEntityTypeConfiguration<SupportTicket>
{
    public void Configure(EntityTypeBuilder<SupportTicket> builder)
    {
        builder.ToTable("SupportTickets");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Reference).HasMaxLength(50).IsRequired();
        builder.Property(t => t.CustomerName).HasMaxLength(300).IsRequired();
        builder.Property(t => t.CustomerEmail).HasMaxLength(320);
        builder.Property(t => t.Subject).HasMaxLength(300).IsRequired();
        builder.Property(t => t.Description).IsRequired();
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(t => t.Priority).HasConversion<string>().HasMaxLength(30);
        builder.Property(t => t.Sentiment).HasConversion<string?>().HasMaxLength(30);
        builder.Property(t => t.Resolution);
        builder.Property(t => t.RowVersion).IsRowVersion();

        Converters.JsonStringList(builder, "_tags", "Tags", 2000);

        builder.HasMany(t => t.Notes).WithOne().HasForeignKey(n => n.TicketId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(t => t.Notes).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(t => new { t.TenantId, t.Reference }).IsUnique();
        builder.HasIndex(t => new { t.TenantId, t.Status, t.Priority });
        builder.HasIndex(t => t.SlaDueAt);
    }
}

public sealed class TicketNoteConfiguration : IEntityTypeConfiguration<TicketNote>
{
    public void Configure(EntityTypeBuilder<TicketNote> builder)
    {
        builder.ToTable("TicketNotes");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Body).IsRequired();
        builder.HasIndex(n => new { n.TicketId, n.CreatedAt });
    }
}

public sealed class WebhookSubscriptionConfiguration : IEntityTypeConfiguration<WebhookSubscription>
{
    public void Configure(EntityTypeBuilder<WebhookSubscription> builder)
    {
        builder.ToTable("WebhookSubscriptions");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Name).HasMaxLength(200).IsRequired();
        builder.Property(s => s.Url).HasMaxLength(2000).IsRequired();
        builder.Property(s => s.SecretCipher).HasMaxLength(500).IsRequired();
        builder.Property(s => s.Filter).HasMaxLength(1000);
        builder.Property(s => s.RowVersion).IsRowVersion();

        Converters.JsonStringList(builder, "_eventTypes", "EventTypes", 4000);

        builder.HasMany(s => s.Deliveries).WithOne().HasForeignKey(d => d.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(s => s.Deliveries).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(s => new { s.TenantId, s.IsActive });
    }
}

public sealed class WebhookDeliveryConfiguration : IEntityTypeConfiguration<WebhookDelivery>
{
    public void Configure(EntityTypeBuilder<WebhookDelivery> builder)
    {
        builder.ToTable("WebhookDeliveries");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.EventType).HasMaxLength(200).IsRequired();
        builder.Property(d => d.Payload).IsRequired();
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(d => d.ResponseBody).HasMaxLength(2000);
        builder.Property(d => d.Error).HasMaxLength(1000);

        // Drives the retry sweep.
        builder.HasIndex(d => new { d.Status, d.NextAttemptAt });
        builder.HasIndex(d => d.EventId);
    }
}

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Type).HasMaxLength(300).IsRequired();
        builder.Property(m => m.Payload).IsRequired();
        builder.Property(m => m.CorrelationId).HasMaxLength(100);
        builder.Property(m => m.Error).HasMaxLength(2000);

        // Unprocessed rows in arrival order - the relay's only query.
        builder.HasIndex(m => new { m.ProcessedOn, m.OccurredOn });
    }
}

public sealed class AuditEntryConfiguration : IEntityTypeConfiguration<AuditEntry>
{
    public void Configure(EntityTypeBuilder<AuditEntry> builder)
    {
        builder.ToTable("AuditEntries");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.EntityName).HasMaxLength(200).IsRequired();
        builder.Property(a => a.EntityId).HasMaxLength(100).IsRequired();
        builder.Property(a => a.Operation).HasMaxLength(20).IsRequired();
        builder.Property(a => a.OldValues);
        builder.Property(a => a.NewValues);
        builder.Property(a => a.ChangedColumns).HasMaxLength(2000);
        builder.Property(a => a.UserName).HasMaxLength(200);
        builder.Property(a => a.IpAddress).HasMaxLength(45);
        builder.Property(a => a.UserAgent).HasMaxLength(500);
        builder.Property(a => a.CorrelationId).HasMaxLength(100);

        builder.HasIndex(a => new { a.EntityName, a.EntityId });
        builder.HasIndex(a => a.OccurredAt);
        builder.HasIndex(a => a.CorrelationId);
    }
}

public sealed class SecurityEventConfiguration : IEntityTypeConfiguration<SecurityEvent>
{
    public void Configure(EntityTypeBuilder<SecurityEvent> builder)
    {
        builder.ToTable("SecurityEvents");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.EventType).HasMaxLength(100).IsRequired();
        builder.Property(e => e.Severity).HasMaxLength(20).IsRequired();
        builder.Property(e => e.Subject).HasMaxLength(300);
        builder.Property(e => e.Resource).HasMaxLength(500);
        builder.Property(e => e.Detail).HasMaxLength(2000);
        builder.Property(e => e.IpAddress).HasMaxLength(45);
        builder.Property(e => e.CorrelationId).HasMaxLength(100);

        builder.HasIndex(e => new { e.EventType, e.OccurredAt });
        builder.HasIndex(e => e.UserId);
    }
}

