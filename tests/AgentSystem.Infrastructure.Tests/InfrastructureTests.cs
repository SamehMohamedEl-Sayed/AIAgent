using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Domain.Enums;
using AgentSystem.Infrastructure.Data;
using AgentSystem.Infrastructure.Observability;
using AgentSystem.Infrastructure.Security;
using AgentSystem.Infrastructure.Services.Cache;
using AgentSystem.Infrastructure.Services.FileProcessing;
using AgentSystem.Infrastructure.Webhooks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSystem.Infrastructure.Tests;

public sealed class AesSecretProtectorTests
{
    private static AesSecretProtector CreateProtector()
        => new(Options.Create(new SecurityOptions
        {
            EncryptionKey = Convert.ToBase64String(new byte[32])
        }), NullLogger<AesSecretProtector>.Instance);

    [Fact]
    public void Protect_then_Unprotect_round_trips_the_plaintext()
    {
        var protector = CreateProtector();

        protector.Unprotect(protector.Protect("api-key-value")).Should().Be("api-key-value");
    }

    [Fact]
    public void Encrypting_the_same_value_twice_yields_different_ciphertext()
    {
        var protector = CreateProtector();

        // A random nonce per operation is what prevents ciphertext correlation.
        protector.Protect("same").Should().NotBe(protector.Protect("same"));
    }

    [Fact]
    public void Tampered_ciphertext_is_rejected_rather_than_silently_decrypted()
    {
        var protector = CreateProtector();
        var cipher = protector.Protect("value");

        var bytes = Convert.FromBase64String(cipher);
        bytes[^1] ^= 0xFF;

        var act = () => protector.Unprotect(Convert.ToBase64String(bytes));

        act.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Fact]
    public void A_key_of_the_wrong_length_is_refused_at_construction()
    {
        var act = () => new AesSecretProtector(
            Options.Create(new SecurityOptions { EncryptionKey = Convert.ToBase64String(new byte[16]) }),
            NullLogger<AesSecretProtector>.Instance);

        act.Should().Throw<InvalidOperationException>().WithMessage("*32 bytes*");
    }
}

public sealed class PasswordHasherTests
{
    private static Pbkdf2PasswordHasher CreateHasher(int iterations = 100_000)
        => new(Options.Create(new SecurityOptions { PasswordIterations = iterations }));

    [Fact]
    public void A_correct_password_verifies()
    {
        var hasher = CreateHasher();
        var hash = hasher.Hash("Correct-Horse-Battery-Staple");

        hasher.Verify("Correct-Horse-Battery-Staple", hash).Should().BeTrue();
    }

    [Fact]
    public void An_incorrect_password_does_not_verify()
    {
        var hasher = CreateHasher();

        hasher.Verify("wrong", hasher.Hash("right")).Should().BeFalse();
    }

    [Fact]
    public void The_same_password_hashes_differently_each_time()
    {
        var hasher = CreateHasher();

        hasher.Hash("password").Should().NotBe(hasher.Hash("password"));
    }

    [Fact]
    public void A_malformed_hash_verifies_as_false_rather_than_throwing()
        => CreateHasher().Verify("password", "not-a-valid-hash").Should().BeFalse();

    [Fact]
    public void A_hash_produced_with_fewer_iterations_is_flagged_for_upgrade()
    {
        var legacy = CreateHasher(100_000).Hash("password");

        CreateHasher(200_000).NeedsRehash(legacy).Should().BeTrue();
    }
}

public sealed class PolicyConditionTests
{
    private static PolicyEvaluationContext Context(params (string Key, string? Value)[] attributes)
        => new()
        {
            UserId = Guid.NewGuid(),
            Action = "agent.execute:CreateContract",
            ResourceType = "agent",
            Attributes = attributes.ToDictionary(a => a.Key, a => a.Value)
        };

    [Theory]
    [InlineData("amount gt 1000", "5000", true)]
    [InlineData("amount gt 1000", "500", false)]
    [InlineData("amount le 1000", "1000", true)]
    [InlineData("region eq EMEA", "EMEA", true)]
    [InlineData("region eq EMEA", "APAC", false)]
    [InlineData("region in EMEA,APAC", "APAC", true)]
    [InlineData("region in EMEA,APAC", "AMER", false)]
    [InlineData("name contains bank", "Agent Bank", true)]
    [InlineData("code matches ^WKL-", "WKL-2026-1", true)]
    [InlineData("code matches ^WKL-", "TKT-1", false)]
    public void Conditions_evaluate_against_supplied_attributes(string condition, string value, bool expected)
    {
        var attribute = condition.Split(' ')[0];

        PermissionEvaluator.Evaluate(condition, Context((attribute, value))).Should().Be(expected);
    }

    [Fact]
    public void An_unknown_attribute_fails_the_condition_rather_than_passing_it()
        => PermissionEvaluator.Evaluate("missing eq value", Context()).Should().BeFalse();

    [Fact]
    public void A_malformed_condition_fails_closed()
        => PermissionEvaluator.Evaluate("nonsense", Context()).Should().BeFalse();

    [Fact]
    public void Well_known_attributes_resolve_from_the_context()
        => PermissionEvaluator.Evaluate("resource.type eq agent", Context()).Should().BeTrue();
}

public sealed class InMemoryVectorStoreTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static InMemoryVectorStore CreateStore() => new(NullLogger<InMemoryVectorStore>.Instance);

    private static float[] Vector(params float[] values) => values;

    [Fact]
    public async Task Search_ranks_by_cosine_similarity()
    {
        var store = CreateStore();

        await store.UpsertAsync(
        [
            new VectorRecord(Guid.NewGuid(), Vector(1, 0, 0), "exact match", TenantId),
            new VectorRecord(Guid.NewGuid(), Vector(0, 1, 0), "orthogonal", TenantId)
        ]);

        var matches = await store.SearchAsync(Vector(1, 0, 0), new VectorSearchOptions { TopK = 2, TenantId = TenantId });

        matches.Should().HaveCount(2);
        matches[0].Text.Should().Be("exact match");
        matches[0].Score.Should().BeApproximately(1d, 0.0001d);
    }

    [Fact]
    public async Task Results_are_scoped_to_the_requested_tenant()
    {
        var store = CreateStore();
        var otherTenant = Guid.NewGuid();

        await store.UpsertAsync(
        [
            new VectorRecord(Guid.NewGuid(), Vector(1, 0), "mine", TenantId),
            new VectorRecord(Guid.NewGuid(), Vector(1, 0), "theirs", otherTenant)
        ]);

        var matches = await store.SearchAsync(Vector(1, 0), new VectorSearchOptions { TenantId = TenantId });

        matches.Should().ContainSingle().Which.Text.Should().Be("mine");
    }

    [Fact]
    public async Task Deleting_a_document_removes_all_of_its_chunks()
    {
        var store = CreateStore();
        var documentId = Guid.NewGuid();

        await store.UpsertAsync(
        [
            new VectorRecord(Guid.NewGuid(), Vector(1, 0), "a", TenantId, documentId),
            new VectorRecord(Guid.NewGuid(), Vector(0, 1), "b", TenantId, documentId)
        ]);

        await store.DeleteByDocumentAsync(documentId);

        (await store.CountAsync(TenantId)).Should().Be(0);
    }

    [Fact]
    public void The_lexical_score_is_the_fraction_of_query_terms_present()
    {
        var terms = InMemoryVectorStore.Tokenise("wakala contract maturity");

        InMemoryVectorStore.LexicalScore("the wakala contract matures soon", terms).Should().BeApproximately(2d / 3d, 0.001d);
    }

    [Fact]
    public void Blending_weights_the_vector_and_lexical_scores()
        => InMemoryVectorStore.Blend(1.0d, 0.0d, 0.7d).Should().BeApproximately(0.7d, 0.0001d);

    [Fact]
    public async Task Hybrid_search_promotes_a_passage_matching_the_keywords()
    {
        var store = CreateStore();

        await store.UpsertAsync(
        [
            new VectorRecord(Guid.NewGuid(), Vector(0.9f, 0.1f), "unrelated prose about weather", TenantId),
            new VectorRecord(Guid.NewGuid(), Vector(0.8f, 0.2f), "the wakala contract maturity schedule", TenantId)
        ]);

        var matches = await store.HybridSearchAsync(
            Vector(1, 0), "wakala contract maturity",
            new VectorSearchOptions { TopK = 2, TenantId = TenantId, VectorWeight = 0.3d });

        matches[0].Text.Should().Contain("wakala");
    }
}

public sealed class PgVectorLiteralTests
{
    [Fact]
    public void Embeddings_serialise_to_the_pgvector_literal_form()
        => PgVectorStore.ToVectorLiteral([1.5f, -2.25f, 0f]).Should().Be("[1.5,-2.25,0]");
}

public sealed class WebhookSignatureTests
{
    private static WebhookDispatcher CreateDispatcher()
        => new(null!, null!, null!, null!, null!, null!, NullLogger<WebhookDispatcher>.Instance);

    [Fact]
    public void The_signature_is_deterministic_for_the_same_inputs()
    {
        var dispatcher = CreateDispatcher();

        var first = dispatcher.ComputeSignature("secret", """{"a":1}""", 1_700_000_000);
        var second = dispatcher.ComputeSignature("secret", """{"a":1}""", 1_700_000_000);

        first.Should().Be(second);
        first.Should().StartWith("sha256=");
    }

    [Fact]
    public void Changing_the_timestamp_changes_the_signature()
    {
        var dispatcher = CreateDispatcher();

        dispatcher.ComputeSignature("secret", "{}", 1)
            .Should().NotBe(dispatcher.ComputeSignature("secret", "{}", 2));
    }

    [Fact]
    public void An_absent_filter_matches_every_payload()
        => WebhookDispatcher.MatchesFilter(null, """{"eventType":"AgentExecutedEvent"}""").Should().BeTrue();

    [Fact]
    public void A_filter_matches_a_dotted_path_in_the_payload()
        => WebhookDispatcher.MatchesFilter("data.agentId=123", """{"data":{"agentId":"123"}}""").Should().BeTrue();

    [Fact]
    public void A_filter_that_does_not_match_excludes_the_payload()
        => WebhookDispatcher.MatchesFilter("data.agentId=999", """{"data":{"agentId":"123"}}""").Should().BeFalse();
}

public sealed class RateLimiterTests
{
    private static SlidingWindowRateLimiter CreateLimiter()
        => new(
            new MultiLevelCacheService(
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<MultiLevelCacheService>.Instance),
            new NullAgentMetrics());

    [Fact]
    public async Task Requests_within_the_limit_are_admitted_and_the_remainder_decreases()
    {
        var limiter = CreateLimiter();

        var first = await limiter.AcquireAsync("test", "key-a", 3, TimeSpan.FromMinutes(1));
        var second = await limiter.AcquireAsync("test", "key-a", 3, TimeSpan.FromMinutes(1));

        first.IsAllowed.Should().BeTrue();
        first.Remaining.Should().Be(2);
        second.Remaining.Should().Be(1);
    }

    [Fact]
    public async Task Exceeding_the_limit_is_refused_with_a_retry_hint()
    {
        var limiter = CreateLimiter();

        for (var i = 0; i < 2; i++)
        {
            await limiter.AcquireAsync("test", "key-b", 2, TimeSpan.FromMinutes(1));
        }

        var refused = await limiter.AcquireAsync("test", "key-b", 2, TimeSpan.FromMinutes(1));

        refused.IsAllowed.Should().BeFalse();
        refused.Remaining.Should().Be(0);
        refused.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task Different_keys_are_counted_independently()
    {
        var limiter = CreateLimiter();

        await limiter.AcquireAsync("test", "key-c", 1, TimeSpan.FromMinutes(1));
        var other = await limiter.AcquireAsync("test", "key-d", 1, TimeSpan.FromMinutes(1));

        other.IsAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task Reset_clears_the_counter()
    {
        var limiter = CreateLimiter();

        await limiter.AcquireAsync("test", "key-e", 1, TimeSpan.FromMinutes(1));
        await limiter.ResetAsync("test", "key-e");

        (await limiter.AcquireAsync("test", "key-e", 1, TimeSpan.FromMinutes(1))).IsAllowed.Should().BeTrue();
    }
}

public sealed class CacheServiceTests
{
    private static MultiLevelCacheService CreateCache()
        => new(new MemoryCache(new MemoryCacheOptions()), NullLogger<MultiLevelCacheService>.Instance);

    [Fact]
    public async Task A_stored_value_is_returned_on_the_next_read()
    {
        var cache = CreateCache();

        await cache.SetAsync("k", "v", TimeSpan.FromMinutes(1));

        (await cache.GetAsync<string>("k")).Should().Be("v");
    }

    [Fact]
    public async Task A_missing_key_returns_the_default()
        => (await CreateCache().GetAsync<string>("absent")).Should().BeNull();

    [Fact]
    public async Task GetOrCreate_invokes_the_factory_exactly_once_per_key()
    {
        var cache = CreateCache();
        var calls = 0;

        for (var i = 0; i < 3; i++)
        {
            await cache.GetOrCreateAsync("k", _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult("value");
            }, TimeSpan.FromMinutes(1));
        }

        calls.Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_misses_for_one_key_collapse_onto_a_single_factory_call()
    {
        var cache = CreateCache();
        var calls = 0;

        var tasks = Enumerable.Range(0, 20).Select(_ => cache.GetOrCreateAsync("hot", async token =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(20, token);
            return "value";
        }, TimeSpan.FromMinutes(1)));

        await Task.WhenAll(tasks);

        calls.Should().Be(1, "the stampede guard must serialise concurrent misses");
    }

    [Fact]
    public async Task Removal_by_prefix_evicts_the_matching_keys_only()
    {
        var cache = CreateCache();

        await cache.SetAsync("pre:a", "1", TimeSpan.FromMinutes(1));
        await cache.SetAsync("pre:b", "2", TimeSpan.FromMinutes(1));
        await cache.SetAsync("other", "3", TimeSpan.FromMinutes(1));

        await cache.RemoveByPrefixAsync("pre:");

        (await cache.GetAsync<string>("pre:a")).Should().BeNull();
        (await cache.GetAsync<string>("other")).Should().Be("3");
    }
}

public sealed class ExcelServiceTests
{
    [Theory]
    [InlineData("Valid Name", "Valid Name")]
    [InlineData("Has[Bad]Chars:*?/\\", "HasBadChars")]
    [InlineData("", "Sheet1")]
    public void Sheet_names_are_sanitised_for_excel(string input, string expected)
        => ExcelService.SanitiseSheetName(input).Should().Be(expected);

    [Fact]
    public void Sheet_names_are_truncated_to_the_excel_limit()
        => ExcelService.SanitiseSheetName(new string('a', 60)).Length.Should().Be(31);

    [Fact]
    public async Task A_written_workbook_round_trips_through_the_reader()
    {
        var service = new ExcelService(NullLogger<ExcelService>.Instance);

        var rows = new[]
        {
            new SampleRow { Reference = "WKL-1", Amount = 1000m, Currency = "SAR" },
            new SampleRow { Reference = "WKL-2", Amount = 2500.75m, Currency = "USD" }
        };

        var bytes = await service.WriteAsync(rows, "Contracts");

        using var stream = new MemoryStream(bytes);
        var table = await service.ReadAsync(stream);

        table.RowCount.Should().Be(2);
        table.Columns.Should().Contain("Reference");
        table.Rows[0]["Reference"].Should().Be("WKL-1");
    }

    [Fact]
    public async Task A_template_contains_headers_and_no_data_rows()
    {
        var service = new ExcelService(NullLogger<ExcelService>.Instance);

        var bytes = await service.CreateTemplateAsync<SampleRow>();

        using var stream = new MemoryStream(bytes);
        var table = await service.ReadAsync(stream);

        table.RowCount.Should().Be(0);
        table.Columns.Should().HaveCount(3);
    }

    public sealed class SampleRow
    {
        public string Reference { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string Currency { get; set; } = string.Empty;
    }
}
