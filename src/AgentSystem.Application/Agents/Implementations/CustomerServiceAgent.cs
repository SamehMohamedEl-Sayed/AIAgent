using AgentSystem.Application.Common.Interfaces;
using AgentSystem.Application.Common.Models;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Enums;
using AgentSystem.Domain.Interfaces;
using AgentSystem.SharedKernel.Constants;
using AgentSystem.SharedKernel.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSystem.Application.Agents.Implementations;

/// <summary>
/// Customer-facing support agent. Answers are grounded in retrieved knowledge
/// base passages (RAG) so the model has source material to cite; when retrieval
/// finds nothing relevant the agent says so instead of inventing an answer.
/// </summary>
[AgentType(Domain.Enums.AgentType.CustomerService)]
public sealed class CustomerServiceAgent : BaseAgent
{
    /// <summary>Similarity below which a retrieved passage is treated as irrelevant.</summary>
    private const double RelevanceFloor = 0.35d;

    private const int RetrievedPassages = 6;

    private readonly ISupportTicketRepository _tickets;
    private readonly IConversationRepository _conversations;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IVectorStore _vectors;
    private readonly IAIProviderFactory _providers;

    public CustomerServiceAgent(
        ISupportTicketRepository tickets,
        IConversationRepository conversations,
        IUnitOfWork unitOfWork,
        IVectorStore vectors,
        IAIProviderFactory providers,
        ILogger<CustomerServiceAgent> logger)
        : base(logger)
    {
        _tickets = tickets;
        _conversations = conversations;
        _unitOfWork = unitOfWork;
        _vectors = vectors;
        _providers = providers;
    }

    public override AgentType AgentType => AgentType.CustomerService;

    protected override string DefaultSystemPrompt =>
        "You are a customer support specialist. Answer only from the CONTEXT passages provided. " +
        "Cite the passage number you used in square brackets, for example [2]. " +
        "If the context does not answer the question, reply exactly: " +
        "\"I don't have that information - let me escalate this to a colleague.\"";

    // -----------------------------------------------------------------------
    // HandleInquiry
    // -----------------------------------------------------------------------

    [AgentCapability("HandleInquiry",
        Description = "Answers a customer question using retrieved knowledge-base passages.",
        RequiredPermissions = [Permissions.HandleInquiry],
        InputSchema = """{ "type": "object", "required": ["question"], "properties": { "question": { "type": "string" }, "conversationId": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> HandleInquiryAsync(AgentExecutionRequest request, AgentContext context)
    {
        var question = ReadString(request, "question") ?? request.Prompt;
        if (string.IsNullOrWhiteSpace(question))
        {
            return AgentExecutionResult.Fail("support.question_required", "A 'question' is required.");
        }

        var passages = await RetrieveAsync(question, context).ConfigureAwait(false);

        if (passages.Count == 0)
        {
            // No grounding material - escalate rather than let the model improvise.
            return AgentExecutionResult.Ok(
                "I don't have that information - let me escalate this to a colleague.",
                new { Grounded = false, Passages = 0 }.ToJson());
        }

        var contextBlock = string.Join("\n\n", passages.Select((p, i) => $"[{i + 1}] {p.Text}"));

        var history = await LoadHistoryAsync(context).ConfigureAwait(false);

        var prompt = $"""
            CONTEXT:
            {contextBlock}

            QUESTION:
            {question}
            """;

        var response = await AskAsync(context, prompt, history).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
        }

        await AppendToConversationAsync(context, question, response.Content).ConfigureAwait(false);

        return AgentExecutionResult.Ok(
                response.Content,
                new { Grounded = true, Passages = passages.Count, TopScore = passages[0].Score }.ToJson(),
                new TokenUsage(response.Usage.PromptTokens, response.Usage.CompletionTokens),
                response.EstimatedCost)
            .WithAttribution(response.ProviderKey, response.Model, response.FromCache) with
        {
            Citations = [.. passages.Select(p => p.DocumentId?.ToString() ?? p.Id.ToString())]
        };
    }

    // -----------------------------------------------------------------------
    // SearchKnowledgeBase
    // -----------------------------------------------------------------------

    [AgentCapability("SearchKnowledgeBase",
        Description = "Hybrid vector + keyword search over the knowledge base.",
        RequiredPermissions = [Permissions.SearchDocument],
        Cacheable = true,
        CacheSeconds = 600,
        InputSchema = """{ "type": "object", "required": ["query"], "properties": { "query": { "type": "string" }, "topK": { "type": "number" } } }""")]
    public async Task<AgentExecutionResult> SearchKnowledgeBaseAsync(AgentExecutionRequest request, AgentContext context)
    {
        var query = ReadString(request, "query");
        if (string.IsNullOrWhiteSpace(query))
        {
            return AgentExecutionResult.Fail("support.query_required", "A 'query' is required.");
        }

        var topK = request.Arguments.TryGetProperty("topK", out var topKElement) && topKElement.TryGetInt32(out var k)
            ? Math.Clamp(k, 1, 50)
            : RetrievedPassages;

        var embedding = await EmbedAsync(query, context).ConfigureAwait(false);
        if (embedding is null)
        {
            return AgentExecutionResult.Fail("support.embedding_failed", "The query could not be embedded for search.");
        }

        var matches = await _vectors.HybridSearchAsync(
            embedding,
            query,
            new VectorSearchOptions { TopK = topK, TenantId = context.TenantId, MinScore = RelevanceFloor },
            context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(
            matches.Select(m => new { m.Id, m.DocumentId, m.Score, Excerpt = m.Text.Truncate(400) }),
            $"Found {matches.Count} relevant passage(s) for '{query.Truncate(60)}'.");
    }

    // -----------------------------------------------------------------------
    // CreateSupportTicket
    // -----------------------------------------------------------------------

    public sealed record CreateTicketArgs(
        string CustomerName,
        string Subject,
        string Description,
        TicketPriority Priority = TicketPriority.Normal,
        Guid? CustomerId = null,
        string? CustomerEmail = null);

    [AgentCapability("CreateSupportTicket",
        Description = "Opens a support ticket and links it to the current conversation.",
        RequiredPermissions = [Permissions.HandleInquiry],
        InputSchema = """{ "type": "object", "required": ["customerName", "subject", "description"], "properties": { "customerName": { "type": "string" }, "subject": { "type": "string" }, "description": { "type": "string" }, "priority": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> CreateSupportTicketAsync(AgentExecutionRequest request, AgentContext context)
    {
        var args = request.GetArguments<CreateTicketArgs>();
        if (args is null)
        {
            return AgentExecutionResult.Fail("support.args_invalid", "The ticket payload could not be read.");
        }

        var reference = await _tickets.NextReferenceAsync(context.TenantId, context.CancellationToken).ConfigureAwait(false);

        var ticket = SupportTicket.Create(
            context.TenantId,
            reference,
            args.CustomerName,
            args.Subject,
            args.Description,
            args.Priority,
            args.CustomerId,
            args.CustomerEmail,
            context.ConversationId);

        await _tickets.AddAsync(ticket, context.CancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(new
        {
            ticket.Id,
            ticket.Reference,
            Status = ticket.Status.ToString(),
            Priority = ticket.Priority.ToString(),
            ticket.SlaDueAt
        }, $"Ticket {reference} was opened at {ticket.Priority} priority, due by {ticket.SlaDueAt:u}.");
    }

    // -----------------------------------------------------------------------
    // UpdateTicketStatus
    // -----------------------------------------------------------------------

    public sealed record TicketUpdateArgs(Guid TicketId, TicketStatus Status, string? Note, string? Resolution);

    [AgentCapability("UpdateTicketStatus",
        Description = "Transitions a ticket and optionally records a resolution.",
        RequiredPermissions = [Permissions.ResolveTicket],
        InputSchema = """{ "type": "object", "required": ["ticketId", "status"], "properties": { "ticketId": { "type": "string" }, "status": { "type": "string" }, "note": { "type": "string" }, "resolution": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> UpdateTicketStatusAsync(AgentExecutionRequest request, AgentContext context)
    {
        var args = request.GetArguments<TicketUpdateArgs>();
        if (args is null || args.TicketId == Guid.Empty)
        {
            return AgentExecutionResult.Fail("support.args_invalid", "'ticketId' and 'status' are required.");
        }

        var ticket = await _tickets.GetByIdAsync(args.TicketId, context.CancellationToken).ConfigureAwait(false);
        if (ticket is null)
        {
            return AgentExecutionResult.Fail("support.ticket_not_found", $"Ticket '{args.TicketId}' was not found.");
        }

        var previous = ticket.Status;

        try
        {
            if (args.Status is TicketStatus.Resolved && !string.IsNullOrWhiteSpace(args.Resolution))
            {
                ticket.Resolve(args.Resolution);
            }
            else
            {
                ticket.ChangeStatus(args.Status);
            }

            if (!string.IsNullOrWhiteSpace(args.Note))
            {
                ticket.AddNote(args.Note, isInternal: false, context.UserId, isAgentGenerated: true);
            }
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            return AgentExecutionResult.Fail(ex.Code, ex.Message);
        }

        _tickets.Update(ticket);
        await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(new
        {
            ticket.Reference,
            From = previous.ToString(),
            To = ticket.Status.ToString()
        }, $"Ticket {ticket.Reference} moved from {previous} to {ticket.Status}.");
    }

    // -----------------------------------------------------------------------
    // GetTicketHistory
    // -----------------------------------------------------------------------

    [AgentCapability("GetTicketHistory",
        Description = "Lists a customer's tickets, most recent first.",
        RequiredPermissions = [Permissions.ViewData],
        InputSchema = """{ "type": "object", "required": ["customerId"], "properties": { "customerId": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> GetTicketHistoryAsync(AgentExecutionRequest request, AgentContext context)
    {
        var raw = ReadString(request, "customerId");
        if (!Guid.TryParse(raw, out var customerId))
        {
            return AgentExecutionResult.Fail("support.customer_id_invalid", "A valid 'customerId' is required.");
        }

        var tickets = await _tickets.GetForCustomerAsync(context.TenantId, customerId, context.CancellationToken).ConfigureAwait(false);

        // Sensitive fields are withheld unless the caller is explicitly cleared.
        var canSeeSensitive = context.HasPermission(Permissions.ViewSensitiveData);

        return AgentExecutionResult.Data(tickets.Select(t => new
        {
            t.Reference,
            t.Subject,
            Status = t.Status.ToString(),
            Priority = t.Priority.ToString(),
            t.CreatedAt,
            t.ResolvedAt,
            CustomerEmail = canSeeSensitive ? t.CustomerEmail : null,
            Resolution = canSeeSensitive ? t.Resolution : null
        }), $"{tickets.Count} ticket(s) found for the customer.");
    }

    // -----------------------------------------------------------------------
    // SentimentAnalysis
    // -----------------------------------------------------------------------

    [AgentCapability("SentimentAnalysis",
        Description = "Classifies text sentiment on a five-point scale.",
        RequiredPermissions = [Permissions.HandleInquiry],
        Cacheable = true,
        CacheSeconds = 3600,
        InputSchema = """{ "type": "object", "required": ["text"], "properties": { "text": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> SentimentAnalysisAsync(AgentExecutionRequest request, AgentContext context)
    {
        var text = ReadString(request, "text") ?? request.Prompt;
        if (string.IsNullOrWhiteSpace(text))
        {
            return AgentExecutionResult.Fail("support.text_required", "A 'text' value is required.");
        }

        // A doubled '$' prefix lets the JSON braces stay literal while '{{text}}'
        // remains the interpolation hole.
        var prompt = $$"""
            Classify the sentiment of the message below.
            Respond with JSON only: {"sentiment": "VeryNegative|Negative|Neutral|Positive|VeryPositive", "confidence": 0.0-1.0, "reason": "short explanation"}

            MESSAGE:
            {{text}}
            """;

        var response = await AskAsync(context, prompt, jsonMode: true).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
        }

        var parsed = ParseJson<SentimentResult>(response.Content);
        if (parsed is null || !Enum.TryParse<Sentiment>(parsed.Sentiment, ignoreCase: true, out var sentiment))
        {
            return AgentExecutionResult.Fail("support.sentiment_unparsable", "The classifier returned an unrecognised sentiment.");
        }

        if (context.ConversationId is { } conversationId)
        {
            var conversation = await _conversations.GetByIdAsync(conversationId, context.CancellationToken).ConfigureAwait(false);
            if (conversation is not null)
            {
                conversation.RecordSentiment(sentiment);
                _conversations.Update(conversation);
                await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
            }
        }

        return AgentExecutionResult.Data(new
        {
            Sentiment = sentiment.ToString(),
            Score = (int)sentiment,
            parsed.Confidence,
            parsed.Reason
        }, $"Sentiment: {sentiment} (confidence {parsed.Confidence:0.00}).");
    }

    private sealed record SentimentResult(string Sentiment, double Confidence, string? Reason);

    // -----------------------------------------------------------------------
    // ChatContinuation
    // -----------------------------------------------------------------------

    [AgentCapability("ChatContinuation",
        Description = "Continues an existing conversation using its stored context window.",
        RequiredPermissions = [Permissions.HandleInquiry],
        InputSchema = """{ "type": "object", "required": ["message"], "properties": { "message": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> ChatContinuationAsync(AgentExecutionRequest request, AgentContext context)
    {
        var message = ReadString(request, "message") ?? request.Prompt;
        if (string.IsNullOrWhiteSpace(message))
        {
            return AgentExecutionResult.Fail("support.message_required", "A 'message' is required.");
        }

        if (context.ConversationId is null)
        {
            return AgentExecutionResult.Fail("support.conversation_required", "ChatContinuation requires an existing conversation.");
        }

        var history = await LoadHistoryAsync(context).ConfigureAwait(false);
        var response = await AskAsync(context, message, history).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            return AgentExecutionResult.Fail(response.ErrorCode!, response.ErrorMessage!);
        }

        await AppendToConversationAsync(context, message, response.Content).ConfigureAwait(false);

        return AgentExecutionResult.Ok(
                response.Content,
                null,
                new TokenUsage(response.Usage.PromptTokens, response.Usage.CompletionTokens),
                response.EstimatedCost)
            .WithAttribution(response.ProviderKey, response.Model, response.FromCache);
    }

    // -----------------------------------------------------------------------
    // EscalateToHuman
    // -----------------------------------------------------------------------

    public sealed record EscalationArgs(string Reason, Guid? TicketId, Guid? AssignTo);

    [AgentCapability("EscalateToHuman",
        Description = "Hands the conversation and any linked ticket to a human colleague.",
        RequiredPermissions = [Permissions.EscalateTicket],
        InputSchema = """{ "type": "object", "required": ["reason"], "properties": { "reason": { "type": "string" }, "ticketId": { "type": "string" }, "assignTo": { "type": "string" } } }""")]
    public async Task<AgentExecutionResult> EscalateToHumanAsync(AgentExecutionRequest request, AgentContext context)
    {
        var args = request.GetArguments<EscalationArgs>();
        if (args is null || string.IsNullOrWhiteSpace(args.Reason))
        {
            return AgentExecutionResult.Fail("support.reason_required", "An escalation 'reason' is required.");
        }

        var escalated = new List<string>();

        if (context.ConversationId is { } conversationId)
        {
            var conversation = await _conversations.GetByIdAsync(conversationId, context.CancellationToken).ConfigureAwait(false);
            if (conversation is not null)
            {
                conversation.Escalate(args.Reason, args.AssignTo);
                _conversations.Update(conversation);
                escalated.Add($"conversation {conversationId}");
            }
        }

        if (args.TicketId is { } ticketId)
        {
            var ticket = await _tickets.GetByIdAsync(ticketId, context.CancellationToken).ConfigureAwait(false);
            if (ticket is not null)
            {
                ticket.Escalate(args.Reason, args.AssignTo);
                _tickets.Update(ticket);
                escalated.Add($"ticket {ticket.Reference}");
            }
        }

        if (escalated.Count == 0)
        {
            return AgentExecutionResult.Fail("support.nothing_to_escalate", "Neither a conversation nor a ticket was available to escalate.");
        }

        await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);

        return AgentExecutionResult.Data(new
        {
            Escalated = escalated,
            args.Reason,
            AssignedTo = args.AssignTo
        }, $"Escalated {string.Join(" and ", escalated)} to a human colleague.");
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private async Task<IReadOnlyList<VectorMatch>> RetrieveAsync(string question, AgentContext context)
    {
        var embedding = await EmbedAsync(question, context).ConfigureAwait(false);
        if (embedding is null)
        {
            return [];
        }

        return await _vectors.HybridSearchAsync(
            embedding,
            question,
            new VectorSearchOptions
            {
                TopK = RetrievedPassages,
                TenantId = context.TenantId,
                MinScore = RelevanceFloor
            },
            context.CancellationToken).ConfigureAwait(false);
    }

    private async Task<float[]?> EmbedAsync(string text, AgentContext context)
    {
        var provider = _providers.Get(context.Configuration.ProviderKey);

        var response = await provider.CreateEmbeddingAsync(
            new EmbeddingRequest
            {
                Inputs = [text],
                TenantId = context.TenantId,
                CorrelationId = context.CorrelationId
            },
            context.CancellationToken).ConfigureAwait(false);

        if (!response.IsSuccess || response.Embeddings.Count == 0)
        {
            Logger.LogWarning("Embedding failed for tenant {TenantId}: {Error}", context.TenantId, response.ErrorMessage);
            return null;
        }

        return response.Embeddings[0];
    }

    private async Task<IReadOnlyList<AIMessage>> LoadHistoryAsync(AgentContext context)
    {
        if (context.ConversationId is not { } conversationId || !context.Configuration.MemoryEnabled)
        {
            return [];
        }

        var conversation = await _conversations
            .GetWithMessagesAsync(conversationId, context.Configuration.MemoryWindow, context.CancellationToken)
            .ConfigureAwait(false);

        if (conversation is null)
        {
            return [];
        }

        return [.. conversation
            .GetContextWindow(context.Configuration.MemoryWindow)
            .Where(m => m.Role is MessageRole.User or MessageRole.Assistant)
            .Select(m => new AIMessage(m.Role, m.Content))];
    }

    private async Task AppendToConversationAsync(AgentContext context, string question, string answer)
    {
        if (context.ConversationId is not { } conversationId)
        {
            return;
        }

        var conversation = await _conversations.GetByIdAsync(conversationId, context.CancellationToken).ConfigureAwait(false);
        if (conversation is null)
        {
            return;
        }

        conversation.Append(MessageRole.User, question, question.Length / 4);
        conversation.Append(MessageRole.Assistant, answer, answer.Length / 4);
        _conversations.Update(conversation);

        await _unitOfWork.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
    }

    private static string? ReadString(AgentExecutionRequest request, string property)
        => request.Arguments.TryGetProperty(property, out var element) && element.ValueKind == System.Text.Json.JsonValueKind.String
            ? element.GetString()
            : null;
}
