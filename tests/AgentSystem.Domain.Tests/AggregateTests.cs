using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.Domain.Exceptions;
using AgentSystem.Domain.ValueObjects;

namespace AgentSystem.Domain.Tests;

public sealed class AgentAggregateTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static Agent CreateAgent(AgentType type = AgentType.CustomerService)
        => Agent.Create(TenantId, "Test Agent", type, AgentConfiguration.Default());

    [Fact]
    public void Create_raises_a_creation_event()
    {
        var agent = CreateAgent();

        agent.DomainEvents.Should().ContainSingle().Which.Should().BeOfType<AgentCreatedEvent>();
        agent.State.Should().Be(AgentState.Idle);
        agent.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void A_custom_agent_must_declare_an_implementation_type()
    {
        var act = () => Agent.Create(TenantId, "Custom", AgentType.Custom, AgentConfiguration.Default());

        act.Should().Throw<DomainValidationException>().Which.Code.Should().Be("agent.custom_requires_implementation");
    }

    [Fact]
    public void Legal_transitions_are_accepted()
    {
        var agent = CreateAgent();

        agent.TransitionTo(AgentState.Initializing);
        agent.TransitionTo(AgentState.Ready);
        agent.TransitionTo(AgentState.Processing);
        agent.TransitionTo(AgentState.Completed);

        agent.State.Should().Be(AgentState.Completed);
    }

    [Fact]
    public void Illegal_transitions_are_rejected()
    {
        var agent = CreateAgent();

        var act = () => agent.TransitionTo(AgentState.Processing);

        act.Should().Throw<InvalidStateTransitionException>();
    }

    [Fact]
    public void A_destroyed_agent_cannot_transition_again()
    {
        var agent = CreateAgent();
        agent.TransitionTo(AgentState.Destroyed);

        agent.CanTransitionTo(AgentState.Ready).Should().BeFalse();
    }

    [Fact]
    public void Duplicate_capability_names_are_rejected()
    {
        var agent = CreateAgent();
        agent.AddCapability("Summarise", null, "{}");

        var act = () => agent.AddCapability("summarise", null, "{}");

        act.Should().Throw<BusinessRuleViolationException>().Which.Code.Should().Be("agent.capability_duplicate");
    }

    [Fact]
    public void A_disabled_agent_refuses_to_begin_an_execution()
    {
        var agent = CreateAgent();
        agent.Disable();

        var act = () => agent.BeginExecution("Prompt", "{}", null, "corr-1");

        act.Should().Throw<BusinessRuleViolationException>().Which.Code.Should().Be("agent.disabled");
    }

    [Fact]
    public void Completing_an_execution_records_usage_and_raises_an_event()
    {
        var agent = CreateAgent();
        var execution = agent.BeginExecution("Prompt", "{}", Guid.NewGuid(), "corr-1");

        agent.CompleteExecution(execution, "answer", new TokenAccounting(10, 20), 0.05m);

        execution.Status.Should().Be(ExecutionStatus.Succeeded);
        execution.PromptTokens.Should().Be(10);
        execution.CompletionTokens.Should().Be(20);
        agent.TotalExecutions.Should().Be(1);
        agent.FailedExecutions.Should().Be(0);
        agent.SuccessRate.Should().Be(1d);
        agent.DomainEvents.OfType<AgentExecutedEvent>().Should().ContainSingle();
    }

    [Fact]
    public void Failing_an_execution_lowers_the_success_rate()
    {
        var agent = CreateAgent();

        var first = agent.BeginExecution("Prompt", "{}", null, "c1");
        agent.CompleteExecution(first, "ok", TokenAccounting.None, 0m);

        var second = agent.BeginExecution("Prompt", "{}", null, "c2");
        agent.FailExecution(second, "provider.timeout", "timed out");

        agent.TotalExecutions.Should().Be(2);
        agent.FailedExecutions.Should().Be(1);
        agent.SuccessRate.Should().Be(0.5d);
    }

    [Fact]
    public void An_execution_cannot_be_closed_twice()
    {
        var agent = CreateAgent();
        var execution = agent.BeginExecution("Prompt", "{}", null, "c1");
        agent.CompleteExecution(execution, "ok", TokenAccounting.None, 0m);

        var act = () => execution.Cancel();

        act.Should().Throw<InvalidStateTransitionException>();
    }
}

public sealed class WakalaContractTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static WakalaContract CreateContract(decimal principal = 1_000_000m, decimal profitRate = 4.75m, decimal feeRate = 0.75m)
        => WakalaContract.Create(
            TenantId,
            "WKL-2026-000001",
            "Principal Bank",
            "Agent Bank",
            Money.Create(principal, "SAR"),
            profitRate,
            feeRate,
            new DateOnly(2026, 1, 1),
            new DateOnly(2027, 1, 1));

    [Fact]
    public void Creation_requires_a_maturity_after_the_start_date()
    {
        var act = () => WakalaContract.Create(
            TenantId, "WKL-1", "P", "A", Money.Create(1000m), 4m, 1m,
            new DateOnly(2026, 6, 1), new DateOnly(2026, 1, 1));

        act.Should().Throw<DomainValidationException>().Which.Code.Should().Be("wakala.dates_invalid");
    }

    [Fact]
    public void A_contract_cannot_be_activated_before_terms_exist()
    {
        var contract = CreateContract();
        contract.ChangeStatus(WakalaContractStatus.UnderReview);
        contract.ChangeStatus(WakalaContractStatus.Approved);

        var act = () => contract.ChangeStatus(WakalaContractStatus.Active);

        act.Should().Throw<BusinessRuleViolationException>().Which.Code.Should().Be("wakala.no_terms");
    }

    [Fact]
    public void Terms_are_locked_once_the_contract_leaves_review()
    {
        var contract = CreateContract();
        contract.AddTerm("T1", "Capital is repayable at maturity.");
        contract.ChangeStatus(WakalaContractStatus.UnderReview);
        contract.ChangeStatus(WakalaContractStatus.Approved);

        var act = () => contract.AddTerm("T2", "Late term.");

        act.Should().Throw<BusinessRuleViolationException>().Which.Code.Should().Be("wakala.terms_locked");
    }

    [Fact]
    public void A_withdrawal_beyond_the_invested_balance_is_refused()
    {
        var contract = ActiveContract();
        contract.RecordTransaction(WakalaTransactionType.Deposit, Money.Create(500_000m, "SAR"), new DateOnly(2026, 1, 2));

        var act = () => contract.RecordTransaction(
            WakalaTransactionType.Withdrawal, Money.Create(600_000m, "SAR"), new DateOnly(2026, 2, 1));

        act.Should().Throw<BusinessRuleViolationException>().Which.Code.Should().Be("wakala.insufficient_balance");
    }

    [Fact]
    public void Deposits_increase_and_withdrawals_decrease_the_invested_balance()
    {
        var contract = ActiveContract();

        contract.RecordTransaction(WakalaTransactionType.Deposit, Money.Create(500_000m, "SAR"), new DateOnly(2026, 1, 2));
        contract.RecordTransaction(WakalaTransactionType.Withdrawal, Money.Create(200_000m, "SAR"), new DateOnly(2026, 3, 1));

        contract.InvestedBalance.Amount.Should().Be(300_000m);
        contract.Transactions.Should().HaveCount(2);
    }

    [Fact]
    public void Returns_accrue_pro_rata_over_the_elapsed_tenor_net_of_the_agency_fee()
    {
        var contract = ActiveContract();
        contract.RecordTransaction(WakalaTransactionType.Deposit, Money.Create(1_000_000m, "SAR"), new DateOnly(2026, 1, 1));

        // Half a year at 4.75% gross, less 0.75% agency fee on the principal.
        var calculation = contract.CalculateReturns(new DateOnly(2026, 7, 2));

        calculation.ElapsedDays.Should().Be(182);
        calculation.GrossProfit.Amount.Should().BeApproximately(23_684.93m, 1m);
        calculation.AgencyFee.Amount.Should().BeApproximately(3_739.73m, 1m);
        calculation.NetProfit.Amount.Should().BeApproximately(19_945.21m, 1m);
    }

    [Fact]
    public void Returns_never_accrue_beyond_maturity()
    {
        var contract = ActiveContract();

        var atMaturity = contract.CalculateReturns(new DateOnly(2027, 1, 1));
        var wellAfter = contract.CalculateReturns(new DateOnly(2030, 1, 1));

        wellAfter.ElapsedDays.Should().Be(atMaturity.ElapsedDays);
    }

    [Fact]
    public void ValidateTerms_reports_every_failing_term_rather_than_the_first()
    {
        var contract = CreateContract();
        contract.AddTerm("CURRENCY", "Settlement currency", validationRule: "equals:SAR");
        contract.AddTerm("MIN", "Minimum ticket", validationRule: "min:100000");
        contract.AddTerm("TYPE", "Instrument type", validationRule: "oneof:Wakala|Murabaha");

        var failures = contract.ValidateTerms(new Dictionary<string, string?>
        {
            ["CURRENCY"] = "USD",
            ["MIN"] = "50000",
            ["TYPE"] = "Wakala"
        });

        failures.Should().BeEquivalentTo(["CURRENCY", "MIN"]);
    }

    private static WakalaContract ActiveContract()
    {
        var contract = CreateContract();
        contract.AddTerm("T1", "Capital is repayable at maturity.");
        contract.ChangeStatus(WakalaContractStatus.UnderReview);
        contract.ChangeStatus(WakalaContractStatus.Approved);
        contract.ChangeStatus(WakalaContractStatus.Active);
        return contract;
    }
}

public sealed class SupportTicketTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private static SupportTicket CreateTicket(TicketPriority priority = TicketPriority.Normal)
        => SupportTicket.Create(TenantId, "TKT-2026-000001", "Acme Ltd", "Cannot sign in", "Details here.", priority);

    [Fact]
    public void The_sla_deadline_follows_the_priority()
    {
        var urgent = CreateTicket(TicketPriority.Urgent);

        urgent.SlaDueAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(4), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void A_very_negative_sentiment_raises_the_priority()
    {
        var ticket = CreateTicket();

        ticket.RecordSentiment(Sentiment.VeryNegative);

        ticket.Priority.Should().Be(TicketPriority.High);
    }

    [Fact]
    public void Resolving_records_the_resolution_and_stops_the_sla_clock()
    {
        var ticket = CreateTicket();

        ticket.Resolve("Password reset.");

        ticket.Status.Should().Be(TicketStatus.Resolved);
        ticket.Resolution.Should().Be("Password reset.");
        ticket.ResolvedAt.Should().NotBeNull();
        ticket.IsBreachingSla.Should().BeFalse();
    }

    [Fact]
    public void A_closed_ticket_cannot_be_escalated()
    {
        var ticket = CreateTicket();
        ticket.ChangeStatus(TicketStatus.Closed);

        var act = () => ticket.Escalate("Customer is unhappy.");

        act.Should().Throw<BusinessRuleViolationException>().Which.Code.Should().Be("ticket.closed");
    }

    [Fact]
    public void Escalation_assigns_the_ticket_and_adds_an_internal_note()
    {
        var ticket = CreateTicket();
        var assignee = Guid.NewGuid();

        ticket.Escalate("Needs a specialist.", assignee);

        ticket.Status.Should().Be(TicketStatus.Escalated);
        ticket.AssignedTo.Should().Be(assignee);
        ticket.Notes.Should().ContainSingle().Which.IsInternal.Should().BeTrue();
    }
}
