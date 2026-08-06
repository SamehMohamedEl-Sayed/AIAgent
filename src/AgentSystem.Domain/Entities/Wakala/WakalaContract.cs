using AgentSystem.Domain.Common;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Events;
using AgentSystem.Domain.Exceptions;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Guards;

namespace AgentSystem.Domain.Entities.Wakala;

/// <summary>
/// Aggregate root for a Wakala (agency) investment contract: a principal
/// appoints an agent to invest capital for an expected profit rate, against an
/// agency fee. The aggregate owns its terms and its ledger of transactions and
/// is the sole place where the invested balance can change.
/// </summary>
public sealed class WakalaContract : AggregateRoot, ITenantScoped, ISoftDeletable
{
    private readonly List<WakalaTerm> _terms = [];
    private readonly List<WakalaTransaction> _transactions = [];

    private WakalaContract()
    {
    }

    public Guid TenantId { get; set; }

    /// <summary>Human-facing unique reference, e.g. <c>WKL-2026-000123</c>.</summary>
    public string Reference { get; private set; } = null!;

    public string PrincipalName { get; private set; } = null!;

    public string AgentName { get; private set; } = null!;

    public Money Principal { get; private set; } = null!;

    /// <summary>Anticipated annual profit rate as a percentage, e.g. 4.75.</summary>
    public decimal ExpectedProfitRate { get; private set; }

    /// <summary>Agency fee as a percentage of the principal.</summary>
    public decimal AgencyFeeRate { get; private set; }

    public DateOnly StartDate { get; private set; }

    public DateOnly MaturityDate { get; private set; }

    public WakalaContractStatus Status { get; private set; }

    public Money InvestedBalance { get; private set; } = null!;

    public Money RealisedProfit { get; private set; } = null!;

    public string? DocumentStorageKey { get; private set; }

    public Guid? ReviewedBy { get; private set; }

    public DateTimeOffset? ReviewedAt { get; private set; }

    public string? ReviewNotes { get; private set; }

    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }

    public IReadOnlyList<WakalaTerm> Terms => _terms.AsReadOnly();

    public IReadOnlyList<WakalaTransaction> Transactions => _transactions.AsReadOnly();

    public int TenorInDays => MaturityDate.DayNumber - StartDate.DayNumber;

    public bool IsMatured(DateOnly asOf) => asOf >= MaturityDate;

    public static WakalaContract Create(
        Guid tenantId,
        string reference,
        string principalName,
        string agentName,
        Money principal,
        decimal expectedProfitRate,
        decimal agencyFeeRate,
        DateOnly startDate,
        DateOnly maturityDate,
        string? documentStorageKey = null)
    {
        Guard.AgainstEmpty(tenantId);
        Guard.AgainstNull(principal);

        if (principal.Amount <= 0m)
        {
            throw new DomainValidationException("wakala.principal_invalid", "The principal must be greater than zero.");
        }

        if (maturityDate <= startDate)
        {
            throw new DomainValidationException("wakala.dates_invalid", "The maturity date must be after the start date.");
        }

        if (expectedProfitRate is < 0m or > 100m)
        {
            throw new DomainValidationException("wakala.profit_rate_invalid", "The expected profit rate must be between 0 and 100.");
        }

        if (agencyFeeRate is < 0m or > 100m)
        {
            throw new DomainValidationException("wakala.fee_rate_invalid", "The agency fee rate must be between 0 and 100.");
        }

        var contract = new WakalaContract
        {
            TenantId = tenantId,
            Reference = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(reference), 50).Trim().ToUpperInvariant(),
            PrincipalName = Guard.AgainstNullOrWhiteSpace(principalName).Trim(),
            AgentName = Guard.AgainstNullOrWhiteSpace(agentName).Trim(),
            Principal = principal,
            ExpectedProfitRate = expectedProfitRate,
            AgencyFeeRate = agencyFeeRate,
            StartDate = startDate,
            MaturityDate = maturityDate,
            Status = WakalaContractStatus.Draft,
            InvestedBalance = Money.Zero(principal.Currency),
            RealisedProfit = Money.Zero(principal.Currency),
            DocumentStorageKey = documentStorageKey
        };

        contract.Raise(new WakalaContractCreatedEvent(contract.Id, tenantId, contract.Reference, principal.Amount, principal.Currency));
        return contract;
    }

    private static readonly Dictionary<WakalaContractStatus, WakalaContractStatus[]> AllowedTransitions = new()
    {
        [WakalaContractStatus.Draft] = [WakalaContractStatus.UnderReview, WakalaContractStatus.Rejected],
        [WakalaContractStatus.UnderReview] = [WakalaContractStatus.Approved, WakalaContractStatus.Rejected, WakalaContractStatus.Draft],
        [WakalaContractStatus.Approved] = [WakalaContractStatus.Active, WakalaContractStatus.Terminated],
        [WakalaContractStatus.Active] = [WakalaContractStatus.Suspended, WakalaContractStatus.Matured, WakalaContractStatus.Terminated],
        [WakalaContractStatus.Suspended] = [WakalaContractStatus.Active, WakalaContractStatus.Terminated],
        [WakalaContractStatus.Matured] = [WakalaContractStatus.Terminated],
        [WakalaContractStatus.Terminated] = [],
        [WakalaContractStatus.Rejected] = [WakalaContractStatus.Draft]
    };

    public bool CanTransitionTo(WakalaContractStatus target)
        => AllowedTransitions.TryGetValue(Status, out var allowed) && allowed.Contains(target);

    public void ChangeStatus(WakalaContractStatus target, string? reason = null)
    {
        if (Status == target)
        {
            return;
        }

        if (!CanTransitionTo(target))
        {
            throw new InvalidStateTransitionException(nameof(WakalaContract), Status.ToString(), target.ToString());
        }

        if (target == WakalaContractStatus.Active && _terms.Count == 0)
        {
            throw new BusinessRuleViolationException("wakala.no_terms", "A contract cannot be activated before its terms are defined.");
        }

        var previous = Status;
        Status = target;
        Raise(new WakalaContractStatusChangedEvent(Id, previous, target, reason));
    }

    public WakalaTerm AddTerm(string code, string text, bool isMandatory = true, string? validationRule = null)
    {
        if (Status is not (WakalaContractStatus.Draft or WakalaContractStatus.UnderReview))
        {
            throw new BusinessRuleViolationException("wakala.terms_locked", "Terms can only be edited while the contract is in draft or under review.");
        }

        if (_terms.Any(t => string.Equals(t.Code, code, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BusinessRuleViolationException("wakala.term_duplicate", $"Term '{code}' already exists on this contract.");
        }

        var term = WakalaTerm.Create(Id, code, text, isMandatory, validationRule);
        _terms.Add(term);
        return term;
    }

    public void RemoveTerm(string code)
    {
        var term = _terms.FirstOrDefault(t => string.Equals(t.Code, code, StringComparison.OrdinalIgnoreCase));
        if (term is null)
        {
            return;
        }

        if (term.IsMandatory)
        {
            throw new BusinessRuleViolationException("wakala.term_mandatory", $"Mandatory term '{code}' cannot be removed.");
        }

        _terms.Remove(term);
    }

    /// <summary>
    /// Validates every term against the supplied answers. Returns the codes of
    /// the terms that failed rather than throwing, so a review can report all
    /// problems at once.
    /// </summary>
    public IReadOnlyList<string> ValidateTerms(IReadOnlyDictionary<string, string?> answers)
        => [.. _terms.Where(term => !term.IsSatisfiedBy(answers.GetValueOrDefault(term.Code))).Select(t => t.Code)];

    public void RecordReview(Guid reviewerId, string? notes, bool approved)
    {
        if (Status is not WakalaContractStatus.UnderReview)
        {
            throw new BusinessRuleViolationException("wakala.not_under_review", "Only a contract under review can be reviewed.");
        }

        ReviewedBy = reviewerId;
        ReviewedAt = DateTimeOffset.UtcNow;
        ReviewNotes = notes;
        ChangeStatus(approved ? WakalaContractStatus.Approved : WakalaContractStatus.Rejected, notes);
    }

    public WakalaTransaction RecordTransaction(WakalaTransactionType type, Money amount, DateOnly valueDate, string? note = null)
    {
        if (Status is not (WakalaContractStatus.Active or WakalaContractStatus.Matured))
        {
            throw new BusinessRuleViolationException("wakala.not_active", "Transactions can only be recorded against an active or matured contract.");
        }

        if (amount.Amount <= 0m)
        {
            throw new DomainValidationException("wakala.amount_invalid", "A transaction amount must be greater than zero.");
        }

        switch (type)
        {
            case WakalaTransactionType.Deposit:
                InvestedBalance = InvestedBalance.Add(amount);
                break;

            case WakalaTransactionType.Withdrawal or WakalaTransactionType.FeeCharge:
                var reduced = InvestedBalance.Subtract(amount);
                if (reduced.IsNegative)
                {
                    throw new BusinessRuleViolationException(
                        "wakala.insufficient_balance",
                        $"A {type} of {amount} exceeds the invested balance of {InvestedBalance}.");
                }

                InvestedBalance = reduced;
                break;

            case WakalaTransactionType.ProfitDistribution:
                RealisedProfit = RealisedProfit.Add(amount);
                break;

            case WakalaTransactionType.Adjustment:
                InvestedBalance = InvestedBalance.Add(amount);
                break;
        }

        var transaction = WakalaTransaction.Create(Id, type, amount, valueDate, note);
        _transactions.Add(transaction);
        Raise(new WakalaTransactionRecordedEvent(Id, transaction.Id, type, amount.Amount));
        return transaction;
    }

    /// <summary>
    /// Expected profit for the elapsed portion of the tenor, on a simple
    /// (non-compounding) actual/365 basis, net of the agency fee.
    /// </summary>
    public WakalaReturnCalculation CalculateReturns(DateOnly asOf)
    {
        var effectiveDate = asOf > MaturityDate ? MaturityDate : asOf;
        var elapsedDays = Math.Max(0, effectiveDate.DayNumber - StartDate.DayNumber);
        var basis = InvestedBalance.Amount > 0m ? InvestedBalance : Principal;

        var grossProfit = basis.Amount * (ExpectedProfitRate / 100m) * (elapsedDays / 365m);
        var agencyFee = Principal.Amount * (AgencyFeeRate / 100m) * (elapsedDays / 365m);

        return new WakalaReturnCalculation(
            AsOf: effectiveDate,
            ElapsedDays: elapsedDays,
            TenorDays: TenorInDays,
            Basis: basis,
            GrossProfit: Money.Create(grossProfit, basis.Currency),
            AgencyFee: Money.Create(agencyFee, basis.Currency),
            NetProfit: Money.Create(grossProfit - agencyFee, basis.Currency),
            RealisedProfit: RealisedProfit);
    }

    public void AttachDocument(string storageKey) => DocumentStorageKey = Guard.AgainstNullOrWhiteSpace(storageKey);

    public void NoteReportGenerated(string reportKind, string storageKey)
        => Raise(new WakalaReportGeneratedEvent(Id, reportKind, storageKey));
}

public sealed record WakalaReturnCalculation(
    DateOnly AsOf,
    int ElapsedDays,
    int TenorDays,
    Money Basis,
    Money GrossProfit,
    Money AgencyFee,
    Money NetProfit,
    Money RealisedProfit)
{
    /// <summary>Difference between what has been distributed and what has accrued.</summary>
    public Money Variance => RealisedProfit.Subtract(NetProfit);
}

/// <summary>
/// One clause of a contract. <see cref="ValidationRule"/> is a small expression
/// evaluated against the answer supplied during review; see
/// <see cref="IsSatisfiedBy"/> for the supported forms.
/// </summary>
public sealed class WakalaTerm : Entity
{
    private WakalaTerm()
    {
    }

    public Guid ContractId { get; private set; }

    public string Code { get; private set; } = null!;

    public string Text { get; private set; } = null!;

    public bool IsMandatory { get; private set; }

    /// <summary>
    /// Supported forms:
    /// <c>required</c>, <c>equals:VALUE</c>, <c>oneof:A|B|C</c>,
    /// <c>min:N</c>, <c>max:N</c>, <c>regex:PATTERN</c>. Null means "no check".
    /// </summary>
    public string? ValidationRule { get; private set; }

    internal static WakalaTerm Create(Guid contractId, string code, string text, bool isMandatory, string? validationRule)
        => new()
        {
            ContractId = contractId,
            Code = Guard.AgainstLongerThan(Guard.AgainstNullOrWhiteSpace(code), 50).Trim().ToUpperInvariant(),
            Text = Guard.AgainstNullOrWhiteSpace(text),
            IsMandatory = isMandatory,
            ValidationRule = validationRule
        };

    public bool IsSatisfiedBy(string? answer)
    {
        if (string.IsNullOrWhiteSpace(ValidationRule))
        {
            return !IsMandatory || !string.IsNullOrWhiteSpace(answer);
        }

        var separatorIndex = ValidationRule.IndexOf(':');
        var op = separatorIndex < 0 ? ValidationRule : ValidationRule[..separatorIndex];
        var operand = separatorIndex < 0 ? string.Empty : ValidationRule[(separatorIndex + 1)..];

        return op.Trim().ToLowerInvariant() switch
        {
            "required" => !string.IsNullOrWhiteSpace(answer),
            "equals" => string.Equals(answer?.Trim(), operand.Trim(), StringComparison.OrdinalIgnoreCase),
            "oneof" => answer is not null && operand.Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Any(o => string.Equals(o.Trim(), answer.Trim(), StringComparison.OrdinalIgnoreCase)),
            "min" => decimal.TryParse(answer, out var minValue) && decimal.TryParse(operand, out var min) && minValue >= min,
            "max" => decimal.TryParse(answer, out var maxValue) && decimal.TryParse(operand, out var max) && maxValue <= max,
            "regex" => answer is not null && System.Text.RegularExpressions.Regex.IsMatch(
                answer, operand, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(250)),
            _ => true
        };
    }

    public void UpdateRule(string? validationRule) => ValidationRule = validationRule;
}

public sealed class WakalaTransaction : Entity
{
    private WakalaTransaction()
    {
    }

    public Guid ContractId { get; private set; }

    public WakalaTransactionType Type { get; private set; }

    public Money Amount { get; private set; } = null!;

    public DateOnly ValueDate { get; private set; }

    public string? Note { get; private set; }

    public DateTimeOffset RecordedAt { get; private set; }

    internal static WakalaTransaction Create(Guid contractId, WakalaTransactionType type, Money amount, DateOnly valueDate, string? note)
        => new()
        {
            ContractId = contractId,
            Type = type,
            Amount = amount,
            ValueDate = valueDate,
            Note = note,
            RecordedAt = DateTimeOffset.UtcNow
        };
}
