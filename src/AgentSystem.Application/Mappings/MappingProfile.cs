using AgentSystem.Application.Agents;
using AgentSystem.Application.DTOs;
using AgentSystem.Domain.Entities.Agents;
using AgentSystem.Domain.Entities.Audit;
using AgentSystem.Domain.Entities.Conversations;
using AgentSystem.Domain.Entities.Documents;
using AgentSystem.Domain.Entities.Identity;
using AgentSystem.Domain.Entities.Integration;
using AgentSystem.Domain.Entities.Support;
using AgentSystem.Domain.Entities.Wakala;
using AutoMapper;

namespace AgentSystem.Application.Mappings;

/// <summary>
/// Entity-to-DTO mappings. Enums are projected as strings so the API contract
/// does not break when an enum's numeric value shifts, and value objects are
/// flattened into primitives.
/// </summary>
public sealed class MappingProfile : Profile
{
    public MappingProfile()
    {
        CreateMap<Agent, AgentDto>()
            .ForMember(d => d.Type, o => o.MapFrom(s => s.Type.ToString()))
            .ForMember(d => d.State, o => o.MapFrom(s => s.State.ToString()))
            .ForMember(d => d.ProviderKey, o => o.MapFrom(s => s.Configuration.ProviderKey))
            .ForMember(d => d.Model, o => o.MapFrom(s => s.Configuration.Model))
            .ForMember(d => d.Temperature, o => o.MapFrom(s => s.Configuration.Temperature))
            .ForMember(d => d.MaxTokens, o => o.MapFrom(s => s.Configuration.MaxTokens))
            .ForMember(d => d.StreamingEnabled, o => o.MapFrom(s => s.Configuration.StreamingEnabled))
            .ForMember(d => d.MemoryEnabled, o => o.MapFrom(s => s.Configuration.MemoryEnabled))
            .ForMember(d => d.SystemPrompt, o => o.MapFrom(s => s.Configuration.SystemPrompt));

        CreateMap<Agent, AgentSummaryDto>()
            .ForCtorParam("Type", o => o.MapFrom(s => s.Type.ToString()))
            .ForCtorParam("State", o => o.MapFrom(s => s.State.ToString()));

        CreateMap<AgentCapability, AgentCapabilityDto>();

        CreateMap<AgentExecution, AgentExecutionDto>()
            .ForMember(d => d.Status, o => o.MapFrom(s => s.Status.ToString()));

        CreateMap<AgentExecutionResult, ExecutionResultDto>()
            .ForMember(d => d.Data, o => o.MapFrom(s => s.DataJson))
            .ForMember(d => d.PromptTokens, o => o.MapFrom(s => s.Usage.PromptTokens))
            .ForMember(d => d.CompletionTokens, o => o.MapFrom(s => s.Usage.CompletionTokens));

        CreateMap<Conversation, ConversationDto>()
            .ForMember(d => d.Status, o => o.MapFrom(s => s.Status.ToString()))
            .ForMember(d => d.LastSentiment, o => o.MapFrom(s => s.LastSentiment.HasValue ? s.LastSentiment.Value.ToString() : null));

        CreateMap<Message, MessageDto>()
            .ForCtorParam("Role", o => o.MapFrom(s => s.Role.ToString()));

        CreateMap<Document, DocumentDto>()
            .ForMember(d => d.Status, o => o.MapFrom(s => s.Status.ToString()))
            .ForMember(d => d.ChunkCount, o => o.MapFrom(s => s.Chunks.Count));

        CreateMap<WakalaContract, WakalaContractDto>()
            .ForMember(d => d.Status, o => o.MapFrom(s => s.Status.ToString()))
            .ForMember(d => d.Principal, o => o.MapFrom(s => s.Principal.Amount))
            .ForMember(d => d.Currency, o => o.MapFrom(s => s.Principal.Currency))
            .ForMember(d => d.InvestedBalance, o => o.MapFrom(s => s.InvestedBalance.Amount))
            .ForMember(d => d.RealisedProfit, o => o.MapFrom(s => s.RealisedProfit.Amount));

        CreateMap<WakalaTerm, WakalaTermDto>();

        CreateMap<WakalaTransaction, WakalaTransactionDto>()
            .ForCtorParam("Type", o => o.MapFrom(s => s.Type.ToString()))
            .ForCtorParam("Amount", o => o.MapFrom(s => s.Amount.Amount))
            .ForCtorParam("Currency", o => o.MapFrom(s => s.Amount.Currency));

        CreateMap<SupportTicket, SupportTicketDto>()
            .ForMember(d => d.Status, o => o.MapFrom(s => s.Status.ToString()))
            .ForMember(d => d.Priority, o => o.MapFrom(s => s.Priority.ToString()))
            .ForMember(d => d.Sentiment, o => o.MapFrom(s => s.Sentiment.HasValue ? s.Sentiment.Value.ToString() : null));

        CreateMap<User, UserDto>()
            .ForMember(d => d.Email, o => o.MapFrom(s => s.Email.Value))
            .ForMember(d => d.Roles, o => o.Ignore())
            .ForMember(d => d.Permissions, o => o.Ignore());

        CreateMap<Role, RoleDto>();

        CreateMap<WebhookSubscription, WebhookSubscriptionDto>();

        CreateMap<AuditEntry, AuditEntryDto>();
    }
}
