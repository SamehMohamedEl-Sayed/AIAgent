using AgentSystem.Domain.Exceptions;
using AgentSystem.Domain.ValueObjects;

namespace AgentSystem.Domain.Tests;

public sealed class EmailTests
{
    [Theory]
    [InlineData("user@example.com")]
    [InlineData("first.last@sub.example.co.uk")]
    [InlineData("USER@EXAMPLE.COM")]
    public void Create_accepts_valid_addresses(string value)
    {
        var email = Email.Create(value);

        email.Value.Should().Be(value.ToLowerInvariant());
    }

    [Theory]
    [InlineData("no-at-sign")]
    [InlineData("@example.com")]
    [InlineData("user@")]
    [InlineData("user@nodot")]
    [InlineData("two@@example.com")]
    public void Create_rejects_invalid_addresses(string value)
    {
        var act = () => Email.Create(value);

        act.Should().Throw<DomainValidationException>().Which.Code.Should().Be("email.invalid");
    }

    [Fact]
    public void Equality_is_structural_and_case_insensitive()
        => Email.Create("User@Example.com").Should().Be(Email.Create("user@example.com"));

    [Fact]
    public void Domain_returns_the_part_after_the_at_sign()
        => Email.Create("user@example.com").Domain.Should().Be("example.com");
}

public sealed class MoneyTests
{
    [Fact]
    public void Add_sums_amounts_of_the_same_currency()
    {
        var result = Money.Create(100.50m, "SAR").Add(Money.Create(49.50m, "SAR"));

        result.Amount.Should().Be(150.00m);
        result.Currency.Should().Be("SAR");
    }

    [Fact]
    public void Combining_different_currencies_is_rejected()
    {
        var act = () => Money.Create(100m, "SAR").Add(Money.Create(100m, "USD"));

        act.Should().Throw<DomainValidationException>().Which.Code.Should().Be("money.currency_mismatch");
    }

    [Fact]
    public void Subtract_can_produce_a_negative_amount_which_callers_must_check()
        => Money.Create(50m).Subtract(Money.Create(80m)).IsNegative.Should().BeTrue();

    [Fact]
    public void Percentage_computes_a_share_of_the_amount()
        => Money.Create(1000m, "SAR").Percentage(4.75m).Amount.Should().Be(47.50m);

    [Fact]
    public void Currency_must_be_a_three_letter_code()
    {
        var act = () => Money.Create(1m, "SARS");

        act.Should().Throw<DomainValidationException>().Which.Code.Should().Be("money.currency_invalid");
    }

    [Fact]
    public void Amounts_are_rounded_to_four_decimal_places()
        => Money.Create(1.234567m).Amount.Should().Be(1.2346m);
}

public sealed class AgentConfigurationTests
{
    [Fact]
    public void With_returns_a_copy_carrying_only_the_supplied_overrides()
    {
        var original = AgentConfiguration.Create("ollama", "llama3.1", temperature: 0.2d, maxTokens: 1000);

        var updated = original.With(temperature: 0.9d);

        updated.Temperature.Should().Be(0.9d);
        updated.Model.Should().Be("llama3.1");
        updated.MaxTokens.Should().Be(1000);
        original.Temperature.Should().Be(0.2d, "the original must remain unchanged");
    }

    [Theory]
    [InlineData(-0.1d)]
    [InlineData(2.1d)]
    public void Temperature_outside_the_supported_range_is_rejected(double temperature)
    {
        var act = () => AgentConfiguration.Create("ollama", "llama3.1", temperature);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void GetValue_coerces_custom_keys_and_falls_back_when_absent()
    {
        var configuration = AgentConfiguration.Create(
            "ollama", "llama3.1",
            extra: new Dictionary<string, object?> { ["rateLimitPerMinute"] = 42 });

        configuration.GetValue("rateLimitPerMinute", 600).Should().Be(42);
        configuration.GetValue("missingKey", 7).Should().Be(7);
    }

    [Fact]
    public void Configurations_with_the_same_values_are_equal()
    {
        var a = AgentConfiguration.Create("ollama", "llama3.1", 0.3d);
        var b = AgentConfiguration.Create("ollama", "llama3.1", 0.3d);

        a.Should().Be(b);
    }
}

public sealed class PermissionSetTests
{
    [Fact]
    public void Create_normalises_case_and_removes_duplicates()
    {
        var set = PermissionSet.Create(["Agent.Create", "agent.create", " agent.view "]);

        set.Count.Should().Be(2);
        set.Contains("AGENT.CREATE").Should().BeTrue();
    }

    [Fact]
    public void Union_and_Except_combine_sets()
    {
        var a = PermissionSet.Create(["a", "b"]);
        var b = PermissionSet.Create(["b", "c"]);

        a.Union(b).Count.Should().Be(3);
        a.Except(b).Values.Should().ContainSingle().Which.Should().Be("a");
    }

    [Fact]
    public void ContainsAll_requires_every_permission()
    {
        var set = PermissionSet.Create(["a", "b"]);

        set.ContainsAll(["a", "b"]).Should().BeTrue();
        set.ContainsAll(["a", "c"]).Should().BeFalse();
        set.ContainsAny(["a", "c"]).Should().BeTrue();
    }
}
