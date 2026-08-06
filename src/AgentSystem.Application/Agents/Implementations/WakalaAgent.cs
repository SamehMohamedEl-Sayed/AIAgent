using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Entities.Wakala;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.Domain.ValueObjects;
using AgentSystem.SharedKernel.Abstractions;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Implementations;

/// <summary>
/// Financial / contract-management agent for Wakala agreements.
///
/// Every capability that mutates a contract goes through the aggregate, so the
/// domain invariants (status machine, balance rules, term locking) hold no
/// matter what the model suggests. The model is used for drafting, summarising
/// and explaining - never as the authority on whether an operation is legal.
/// </summary>
[AgentType(Domain.Enums.AgentType.Wakala)]
public sealed class WakalaAgent : BaseAgent
{
    private readonly IWakalaContractRepository _contracts;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditService _audit;
    private readonly IExcelService _excel;
    private readonly IFileStorage _storage;
    private readonly IDateTimeProvider _clock;

    public WakalaAgent(
        IWakalaContractRepository contracts,
        IUnitOfWork unitOfWork,
        IAuditService audit,
        IExcelService excel,
        IFileStorage storage,
        IDateTimeProvider clock,
        ILogger<WakalaAgent> logger)
        : base(logger)
    {
        _contracts = contracts;
        _unitOfWork = unitOfWork;
        _audit = audit;
        _excel = excel;
        _storage = storage;
        _clock = clock;
    }

    public override AgentType AgentType => AgentType.Wakala;

    public override IReadOnlyList<string> RequiredPermissions => [Permissions.ExecuteAgent];

    protected override string DefaultSystemPrompt =>
        "You are a Wakala contract specialist. Wakala is an agency contract in which a principal " +
        "appoints an agent to invest capital for an expected profit rate against an agency fee. " +
        "Be precise with figures, cite the contract reference in every answer, and never state a " +
        "monetary amount that was not present in the supplied data.";

    // -----------------------------------------------------------------------
    // CreateContract
    // -----------------------------------------------------------------------

    public sealed record CreateContractArgs(
        string PrincipalName,
        string AgentName,
        decimal Principal,
        string Currency,
        decimal ExpectedProfitRate,
        decimal AgencyFeeRate,
        DateOnly StartDate,
        DateOnly MaturityDate,
        IReadOnlyList<TermInput>? Terms = null);

    public sealed record TermInput(string Code, string Text, bool IsMandatory = true, string? ValidationRule = null);

    [AgentCapability("CreateContract",
        Description = "Creates a Wakala contract in Draft status with its initial terms.",
        RequiredPermissions = [Permissions.CreateContract],
        InputSchema = """
        {
          "type": "object",
          "required": ["principalName", "agentName", "principal", "currency", "expectedProfitRate", "agencyFeeRate", "startDate", "maturityDate"],
          "properties": {
            "principalName": { "type": "string" },
            "agentName": { "type": "string" },
            "principal": { "type": "number" },
            "currency": { "type": "string" },
            "expectedProfitRate": { "type": "number" },
            "agencyFeeRate": { "type": "number" },
            "startDate": { "type": "string" },
            "maturityDate": { "type": "string" },
            "terms": { "type": "array" }
          }
        }
        """)]
    public async Task<AgentExecutionResult> CreateContractAsync(AgentExecutionRequest request, AgentContext context)
    {
        var args = request.GetArguments<CreateContractArgs>();
        if (args is null)
        {
            return AgentExecutionResult.Fail("wakala.args_invalid", "The contract payload could not be read.");
        }

        var reference = await _contracts.NextReferenceAsync(context.TenantId, context.CancellationToken).ConfigureAwait(false);

        WakalaContract contract;
        try
        {
            contract = WakalaContract.Create(
                context.TenantId,
                reference,
                args.PrincipalName,
                args.AgentName,
                Money.Create(args.Principal, args.Currency),
                args.ExpectedProfitRate,
                args.AgencyFeeRate,
                args.StartDate,
                args.MaturityDate);

            foreach (var term in args.Terms ?? [])
            {
                contract.AddTerm(term.Code, term.Text, term.IsMandatory, term.ValidationRule);
            }
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            return AgentExecutionResult.Fail(ex.Code, ex.Message);
        }

        await _contracts.AddAsync(contract, context.CancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        Logger.LogInformation("Wakala contract {Reference} created for tenant {TenantId}", reference, context.TenantId);

        return AgentExecutionResult.Data(new
        {
            contract.Id,
            contract.Reference,
            Status = contract.Status.ToString(),
            Principal = contract.Principal.ToString(),
            contract.TenorInDays
        }, $"Contract {reference} was created in {contract.Status} status with {contract.Terms.Count} term(s).");
    }

    // -----------------------------------------------------------------------
    // ReviewContract
    // -----------------------------------------------------------------------

    [AgentCapability("ReviewContract",
        Description = "Produces a model-assisted risk review of a contract and its terms.",
        RequiredPermissions = [Permissions.ReviewContract],
        InputSchema = """{ "type": "object", "required": ["contractId"], "properties": { "contractId": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> ReviewContractAsync(AgentExecutionRequest request, AgentContext context)
    {
        if (!TryReadGuid(request, "contractId", out var contractId))
        {
            return AgentExecutionResult.Fail("wakala.contract_id_invalid", "A valid 'contractId' is required.");
        }

        var contract = await _contracts.GetWithLedgerAsync(contractId, context.CancellationToken).ConfigureAwait(false);
        if (contract is null)
        {
            return AgentExecutionResult.Fail("wakala.contract_not_found", $"Contract '{contractId}' was not found.");
        }

        var returns = contract.CalculateReturns(_clock.Today);

        // The model summarises; the numbers come from the aggregate so the
        // review can never quote a figure the domain did not compute.
        var prompt = $"""
            Review this Wakala contract and list the material risks, one per line, most serious first.
            Finish with a single line "RECOMMENDATION: APPROVE" or "RECOMMENDATION: REJECT".

            Reference: {contract.Reference}
            Principal party: {contract.PrincipalName}
            Agent party: {contract.AgentName}
            Principal amount: {contract.Principal}
            Expected profit rate: {contract.ExpectedProfitRate}%
            Agency fee rate: {contract.AgencyFeeRate}%
            Tenor: {contract.TenorInDays} days ({contract.StartDate} to {contract.MaturityDate})
            Status: {contract.Status}
            Invested balance: {contract.InvestedBalance}
            Realised profit: {contract.RealisedProfit}
            Accrued net profit to date: {returns.NetProfit}
            Terms:
            {string.Join('\n', contract.Terms.Select(t => $"- [{t.Code}] {t.Text} (mandatory: {t.IsMandatory}, rule: {t.ValidationRule ?? "none"})"))}
            """;

        var response = await AskAsync(context, prompt).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
        }

        var recommendsApproval = response.Content.Contains("RECOMMENDATION: APPROVE", StringComparison.OrdinalIgnoreCase);

        await _audit.RecordAsync(Domain.Entities.Audit.SecurityEvent.Create(
            "wakala.contract.reviewed",
            succeeded: true,
            tenantId: context.TenantId,
            userId: context.UserId,
            resource: contract.Reference,
            detail: recommendsApproval ? "recommended approve" : "recommended reject",
            correlationId: context.CorrelationId), context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Ok(response.Content, new
        {
            contract.Reference,
            Status = contract.Status.ToString(),
            RecommendsApproval = recommendsApproval,
            AccruedNetProfit = returns.NetProfit.ToString()
        }.ToJson(), new TokenUsage(response.Usage.PromptTokens, response.Usage.CompletionTokens), response.EstimatedCost)
        .WithAttribution(response.ProviderKey, response.Model, response.FromCache);
    }

    // -----------------------------------------------------------------------
    // ValidateTerms
    // -----------------------------------------------------------------------

    public sealed record ValidateTermsArgs(Guid ContractId, Dictionary<string, string?> Answers);

    [AgentCapability("ValidateTerms",
        Description = "Checks supplied answers against every term's validation rule.",
        RequiredPermissions = [Permissions.ReviewContract],
        InputSchema = """{ "type": "object", "required": ["contractId", "answers"], "properties": { "contractId": { "type": "string" }, "answers": { "type": "object" } } }""")]
    public async Task<AgentExecutionResult> ValidateTermsAsync(AgentExecutionRequest request, AgentContext context)
    {
        var args = request.GetArguments<ValidateTermsArgs>();
        if (args is null || args.ContractId == Guid.Empty)
        {
            return AgentExecutionResult.Fail("wakala.args_invalid", "'contractId' and 'answers' are required.");
        }

        var contract = await _contracts.GetWithLedgerAsync(args.ContractId, context.CancellationToken).ConfigureAwait(false);
        if (contract is null)
        {
            return AgentExecutionResult.Fail("wakala.contract_not_found", $"Contract '{args.ContractId}' was not found.");
        }

        var failed = contract.ValidateTerms(args.Answers ?? []);

        return AgentExecutionResult.Data(new
        {
            contract.Reference,
            IsValid = failed.Count == 0,
            FailedTerms = failed,
            CheckedTerms = contract.Terms.Count
        }, failed.Count == 0
            ? $"All {contract.Terms.Count} term(s) on {contract.Reference} are satisfied."
            : $"{failed.Count} term(s) failed validation: {string.Join(", ", failed)}.");
    }

    // -----------------------------------------------------------------------
    // CalculateReturns
    // -----------------------------------------------------------------------

    [AgentCapability("CalculateReturns",
        Description = "Computes accrued gross profit, agency fee and net profit as at a date.",
        RequiredPermissions = [Permissions.ViewData],
        Cacheable = true,
        CacheSeconds = 120,
        InputSchema = """{ "type": "object", "required": ["contractId"], "properties": { "contractId": { "type": "string" }, "asOf": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> CalculateReturnsAsync(AgentExecutionRequest request, AgentContext context)
    {
        if (!TryReadGuid(request, "contractId", out var contractId))
        {
            return AgentExecutionResult.Fail("wakala.contract_id_invalid", "A valid 'contractId' is required.");
        }

        var asOf = _clock.Today;
        if (request.Arguments.TryGetProperty("asOf", out var asOfElement) &&
            DateOnly.TryParse(asOfElement.GetString(), out var parsed))
        {
            asOf = parsed;
        }

        var contract = await _contracts.GetWithLedgerAsync(contractId, context.CancellationToken).ConfigureAwait(false);
        if (contract is null)
        {
            return AgentExecutionResult.Fail("wakala.contract_not_found", $"Contract '{contractId}' was not found.");
        }

        var calculation = contract.CalculateReturns(asOf);

        return AgentExecutionResult.Data(new
        {
            contract.Reference,
            AsOf = calculation.AsOf.ToString("yyyy-MM-dd"),
            calculation.ElapsedDays,
            calculation.TenorDays,
            Basis = calculation.Basis.Amount,
            GrossProfit = calculation.GrossProfit.Amount,
            AgencyFee = calculation.AgencyFee.Amount,
            NetProfit = calculation.NetProfit.Amount,
            RealisedProfit = calculation.RealisedProfit.Amount,
            Variance = calculation.Variance.Amount,
            calculation.Basis.Currency
        }, $"As at {calculation.AsOf:yyyy-MM-dd}, {contract.Reference} has accrued net profit of {calculation.NetProfit}.");
    }

    // -----------------------------------------------------------------------
    // UpdateWakalaStatus
    // -----------------------------------------------------------------------

    public sealed record StatusUpdateArgs(Guid ContractId, WakalaContractStatus Status, string? Reason);

    [AgentCapability("UpdateWakalaStatus",
        Description = "Moves a contract to a new status, subject to the contract status machine.",
        RequiredPermissions = [Permissions.UpdateContractStatus],
        InputSchema = """{ "type": "object", "required": ["contractId", "status"], "properties": { "contractId": { "type": "string" }, "status": { "type": "string" }, "reason": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> UpdateStatusAsync(AgentExecutionRequest request, AgentContext context)
    {
        var args = request.GetArguments<StatusUpdateArgs>();
        if (args is null || args.ContractId == Guid.Empty)
        {
            return AgentExecutionResult.Fail("wakala.args_invalid", "'contractId' and 'status' are required.");
        }

        var contract = await _contracts.GetWithLedgerAsync(args.ContractId, context.CancellationToken).ConfigureAwait(false);
        if (contract is null)
        {
            return AgentExecutionResult.Fail("wakala.contract_not_found", $"Contract '{args.ContractId}' was not found.");
        }

        var previous = contract.Status;

        try
        {
            contract.ChangeStatus(args.Status, args.Reason);
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            return AgentExecutionResult.Fail(ex.Code, ex.Message);
        }

        _contracts.Update(contract);
        await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(new
        {
            contract.Reference,
            From = previous.ToString(),
            To = contract.Status.ToString()
        }, $"Contract {contract.Reference} moved from {previous} to {contract.Status}.");
    }

    // -----------------------------------------------------------------------
    // GenerateWakalaReport
    // -----------------------------------------------------------------------

    [AgentCapability("GenerateWakalaReport",
        Description = "Builds an Excel portfolio report and returns its storage key.",
        RequiredPermissions = [Permissions.GenerateReport],
        InputSchema = """{ "type": "object", "properties": { "status": { "type": "string" }, "maturingBeforeDays": { "type": "number" } } }""")]
    public async Task<AgentExecutionResult> GenerateReportAsync(AgentExecutionRequest request, AgentContext context)
    {
        WakalaContractStatus? statusFilter = null;
        if (request.Arguments.TryGetProperty("status", out var statusElement) &&
            Enum.TryParse<WakalaContractStatus>(statusElement.GetString(), ignoreCase: true, out var parsedStatus))
        {
            statusFilter = parsedStatus;
        }

        DateOnly? maturingBefore = null;
        if (request.Arguments.TryGetProperty("maturingBeforeDays", out var daysElement) && daysElement.TryGetInt32(out var days))
        {
            maturingBefore = _clock.Today.AddDays(days);
        }

        var contracts = await _contracts
            .ListAsync(new Domain.Specifications.ContractsByStatusSpec(context.TenantId, statusFilter, maturingBefore), context.CancellationToken)
            .ConfigureAwait(false);

        var rows = contracts.Select(c =>
        {
            var calculation = c.CalculateReturns(_clock.Today);
            return new WakalaReportRow
            {
                Reference = c.Reference,
                Principal = c.PrincipalName,
                Agent = c.AgentName,
                Status = c.Status.ToString(),
                Amount = c.Principal.Amount,
                Currency = c.Principal.Currency,
                ProfitRate = c.ExpectedProfitRate,
                FeeRate = c.AgencyFeeRate,
                StartDate = c.StartDate.ToString("yyyy-MM-dd"),
                MaturityDate = c.MaturityDate.ToString("yyyy-MM-dd"),
                InvestedBalance = c.InvestedBalance.Amount,
                AccruedNetProfit = calculation.NetProfit.Amount,
                RealisedProfit = c.RealisedProfit.Amount
            };
        }).ToArray();

        var workbook = await _excel.WriteAsync(rows, "Wakala Portfolio", context.CancellationToken).ConfigureAwait(false);

        using var stream = new MemoryStream(workbook);
        var storageKey = await _storage.SaveAsync(
            stream,
            $"wakala-portfolio-{_clock.Today:yyyyMMdd}.xlsx",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            context.TenantId,
            context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(new
        {
            StorageKey = storageKey,
            Contracts = rows.Length,
            TotalPrincipal = rows.Sum(r => r.Amount),
            TotalAccruedProfit = rows.Sum(r => r.AccruedNetProfit)
        }, $"Generated a portfolio report covering {rows.Length} contract(s).");
    }

    // -----------------------------------------------------------------------
    // AuditTrail
    // -----------------------------------------------------------------------

    [AgentCapability("AuditTrail",
        Description = "Returns the full change history and transaction ledger for a contract.",
        RequiredPermissions = [Permissions.ViewAuditTrail],
        InputSchema = """{ "type": "object", "required": ["contractId"], "properties": { "contractId": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> AuditTrailAsync(AgentExecutionRequest request, AgentContext context)
    {
        if (!TryReadGuid(request, "contractId", out var contractId))
        {
            return AgentExecutionResult.Fail("wakala.contract_id_invalid", "A valid 'contractId' is required.");
        }

        var contract = await _contracts.GetWithLedgerAsync(contractId, context.CancellationToken).ConfigureAwait(false);
        if (contract is null)
        {
            return AgentExecutionResult.Fail("wakala.contract_not_found", $"Contract '{contractId}' was not found.");
        }

        var trail = await _audit.GetTrailAsync(nameof(WakalaContract), contractId, context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(new
        {
            contract.Reference,
            Changes = trail.Select(t => new
            {
                t.Operation,
                t.ChangedColumns,
                t.UserName,
                t.OccurredAt,
                t.CorrelationId
            }),
            Ledger = contract.Transactions
                .OrderBy(t => t.ValueDate)
                .Select(t => new
                {
                    Type = t.Type.ToString(),
                    Amount = t.Amount.Amount,
                    t.Amount.Currency,
                    ValueDate = t.ValueDate.ToString("yyyy-MM-dd"),
                    t.Note
                })
        }, $"{contract.Reference}: {trail.Count} audit record(s) and {contract.Transactions.Count} ledger entr(ies).");
    }

    private static bool TryReadGuid(AgentExecutionRequest request, string property, out Guid value)
    {
        value = Guid.Empty;
        return request.Arguments.TryGetProperty(property, out var element) &&
               element.ValueKind == System.Text.Json.JsonValueKind.String &&
               Guid.TryParse(element.GetString(), out value);
    }
}

/// <summary>Flat projection used for the Excel portfolio report.</summary>
public sealed class WakalaReportRow
{
    public string Reference { get; set; } = string.Empty;
    public string Principal { get; set; } = string.Empty;
    public string Agent { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal ProfitRate { get; set; }
    public decimal FeeRate { get; set; }
    public string StartDate { get; set; } = string.Empty;
    public string MaturityDate { get; set; } = string.Empty;
    public decimal InvestedBalance { get; set; }
    public decimal AccruedNetProfit { get; set; }
    public decimal RealisedProfit { get; set; }
}
