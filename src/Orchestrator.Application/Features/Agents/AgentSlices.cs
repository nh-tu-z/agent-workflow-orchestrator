using FluentValidation;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Domain.Agents;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Application.Features.Agents;

public sealed record AgentResponse(
    Guid Id,
    string Name,
    string Role,
    string Description,
    string ModelProvider,
    string ModelId,
    string SystemPrompt,
    double Temperature,
    int MaxTokens,
    bool IsActive,
    bool ExposeAsTool,
    string? ExposedToolUniqueName,
    IReadOnlyList<string> Tools,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static AgentResponse FromDomain(Agent agent) =>
        new(
            agent.Id,
            agent.Name,
            agent.Role,
            agent.Description,
            agent.ModelProvider,
            agent.ModelId,
            agent.SystemPrompt,
            agent.Temperature,
            agent.MaxTokens,
            agent.IsActive,
            agent.ExposeAsTool,
            agent.ExposeAsTool ? $"agent.{RegisteredTool.NormalizeUniqueName(agent.Name)}" : null,
            agent.Tools,
            agent.CreatedAtUtc,
            agent.UpdatedAtUtc);
}

// 1. List Agents Slice
public sealed record ListAgentsQuery : IQuery<IReadOnlyList<AgentResponse>>;

public sealed class ListAgentsHandler(IAgentRepository repository)
    : IQueryHandler<ListAgentsQuery, IReadOnlyList<AgentResponse>>
{
    public async Task<Result<IReadOnlyList<AgentResponse>>> HandleAsync(
        ListAgentsQuery query,
        CancellationToken cancellationToken = default)
    {
        var agents = await repository.ListAsync(cancellationToken);
        IReadOnlyList<AgentResponse> response = agents.Select(AgentResponse.FromDomain).ToList();
        return Result.Success(response);
    }
}

// 2. Get Agent By Id Slice
public sealed record GetAgentByIdQuery(Guid Id) : IQuery<AgentResponse>;

public sealed class GetAgentByIdHandler(IAgentRepository repository)
    : IQueryHandler<GetAgentByIdQuery, AgentResponse>
{
    public async Task<Result<AgentResponse>> HandleAsync(
        GetAgentByIdQuery query,
        CancellationToken cancellationToken = default)
    {
        var agent = await repository.GetByIdAsync(query.Id, cancellationToken);
        if (agent is null)
        {
            return Result.Failure<AgentResponse>(AgentErrors.NotFound(query.Id));
        }

        return Result.Success(AgentResponse.FromDomain(agent));
    }
}

// 3. Create Agent Slice
public sealed record CreateAgentCommand(
    string Name,
    string Role,
    string Description,
    string ModelProvider,
    string ModelId,
    string SystemPrompt,
    double Temperature,
    int MaxTokens,
    IReadOnlyList<string>? Tools,
    bool ExposeAsTool = false) : ICommand<AgentResponse>;

public sealed class CreateAgentValidator : AbstractValidator<CreateAgentCommand>
{
    public CreateAgentValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Role).NotEmpty().MaximumLength(120);
        RuleFor(x => x.ModelProvider).NotEmpty().MaximumLength(60);
        RuleFor(x => x.ModelId).NotEmpty().MaximumLength(100);
        RuleFor(x => x.SystemPrompt).NotEmpty().MaximumLength(8000);
        RuleFor(x => x.Temperature).InclusiveBetween(0.0, 2.0);
        RuleFor(x => x.MaxTokens).InclusiveBetween(128, 128000);
    }
}

public sealed class CreateAgentHandler(
    IAgentRepository repository,
    IToolRegistryRepository toolRepository,
    IValidator<CreateAgentCommand> validator)
    : ICommandHandler<CreateAgentCommand, AgentResponse>
{
    public async Task<Result<AgentResponse>> HandleAsync(
        CreateAgentCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            var firstError = validation.Errors[0];
            return Result.Failure<AgentResponse>(
                Error.Validation($"Agents.{firstError.PropertyName}", firstError.ErrorMessage));
        }

        if (await repository.ExistsByNameAsync(command.Name, null, cancellationToken))
        {
            return Result.Failure<AgentResponse>(AgentErrors.DuplicateName);
        }

        var agentResult = Agent.Create(
            command.Name,
            command.Role,
            command.Description,
            command.ModelProvider,
            command.ModelId,
            command.SystemPrompt,
            command.Temperature,
            command.MaxTokens,
            command.Tools,
            command.ExposeAsTool);

        if (agentResult.IsFailure)
        {
            return Result.Failure<AgentResponse>(agentResult.Error);
        }

        await repository.AddAsync(agentResult.Value, cancellationToken);
        await SyncAgentAsToolRegistrationAsync(agentResult.Value, toolRepository, cancellationToken);

        return Result.Success(AgentResponse.FromDomain(agentResult.Value));
    }

    internal static async Task SyncAgentAsToolRegistrationAsync(
        Agent agent,
        IToolRegistryRepository toolRepository,
        CancellationToken cancellationToken)
    {
        await toolRepository.DeleteByTargetAgentIdAsync(agent.Id, cancellationToken);
        if (!agent.ExposeAsTool)
        {
            return;
        }

        var uniqueName = $"agent.{RegisteredTool.NormalizeUniqueName(agent.Name)}";
        var schema = """{"type":"object","properties":{"objective":{"type":"string","description":"Task or question delegated to this specialist agent"},"context":{"type":"string","description":"Optional upstream context artifact"}},"required":["objective"]}""";

        var toolResult = RegisteredTool.Create(
            uniqueName: uniqueName,
            displayName: $"Agent: {agent.Name}",
            description: $"[Agent-as-a-Tool | {agent.Role} ({agent.ModelProvider}/{agent.ModelId})] {agent.Description}",
            sourceType: ToolSourceType.AgentAsTool,
            category: ToolCategory.AgentAsTool,
            riskLevel: ToolRiskLevel.Low,
            requiresApproval: false,
            maxOutputTokens: ToolOutputPolicy.DefaultMaxOutputTokens,
            inputJsonSchema: schema,
            isEnabled: agent.IsActive,
            targetAgentId: agent.Id);

        if (toolResult.IsSuccess)
        {
            await toolRepository.UpsertBatchAsync([toolResult.Value], cancellationToken);
        }
    }
}

// 4. Update Agent Slice
public sealed record UpdateAgentCommand(
    Guid Id,
    string Name,
    string Role,
    string Description,
    string ModelProvider,
    string ModelId,
    string SystemPrompt,
    double Temperature,
    int MaxTokens,
    bool IsActive,
    IReadOnlyList<string>? Tools,
    bool ExposeAsTool = false) : ICommand<AgentResponse>;

public sealed class UpdateAgentHandler(
    IAgentRepository repository,
    IToolRegistryRepository toolRepository)
    : ICommandHandler<UpdateAgentCommand, AgentResponse>
{
    public async Task<Result<AgentResponse>> HandleAsync(
        UpdateAgentCommand command,
        CancellationToken cancellationToken = default)
    {
        var agent = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (agent is null)
        {
            return Result.Failure<AgentResponse>(AgentErrors.NotFound(command.Id));
        }

        if (await repository.ExistsByNameAsync(command.Name, command.Id, cancellationToken))
        {
            return Result.Failure<AgentResponse>(AgentErrors.DuplicateName);
        }

        var updateResult = agent.Update(
            command.Name,
            command.Role,
            command.Description,
            command.ModelProvider,
            command.ModelId,
            command.SystemPrompt,
            command.Temperature,
            command.MaxTokens,
            command.IsActive,
            command.Tools,
            command.ExposeAsTool);

        if (updateResult.IsFailure)
        {
            return Result.Failure<AgentResponse>(updateResult.Error);
        }

        await repository.UpdateAsync(agent, cancellationToken);
        await CreateAgentHandler.SyncAgentAsToolRegistrationAsync(agent, toolRepository, cancellationToken);

        return Result.Success(AgentResponse.FromDomain(agent));
    }
}

// 5. Delete Agent Slice
public sealed record DeleteAgentCommand(Guid Id) : ICommand;

public sealed class DeleteAgentHandler(
    IAgentRepository repository,
    IToolRegistryRepository toolRepository)
    : ICommandHandler<DeleteAgentCommand>
{
    public async Task<Result> HandleAsync(
        DeleteAgentCommand command,
        CancellationToken cancellationToken = default)
    {
        var agent = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (agent is null)
        {
            return Result.Failure(AgentErrors.NotFound(command.Id));
        }

        await toolRepository.DeleteByTargetAgentIdAsync(agent.Id, cancellationToken);
        await repository.DeleteAsync(agent, cancellationToken);
        return Result.Success();
    }
}
