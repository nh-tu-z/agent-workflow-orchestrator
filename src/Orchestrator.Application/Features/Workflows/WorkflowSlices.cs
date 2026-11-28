using FluentValidation;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.Workflows;

namespace Orchestrator.Application.Features.Workflows;

public sealed record WorkflowNodeDto(
    string NodeId,
    string Label,
    string Type,
    Guid? AgentId,
    string? PromptTemplate,
    double PositionX,
    double PositionY,
    IReadOnlyDictionary<string, string>? Config)
{
    public static WorkflowNodeDto FromDomain(WorkflowNode node) =>
        new(
            node.NodeId,
            node.Label,
            node.Type.ToString(),
            node.AgentId,
            node.PromptTemplate,
            node.PositionX,
            node.PositionY,
            node.Config);

    public WorkflowNode ToDomain()
    {
        if (!Enum.TryParse<WorkflowNodeType>(Type, true, out var parsedType))
        {
            parsedType = WorkflowNodeType.Agent;
        }

        return new WorkflowNode(
            NodeId,
            Label,
            parsedType,
            AgentId,
            PromptTemplate,
            PositionX,
            PositionY,
            Config);
    }
}

public sealed record WorkflowEdgeDto(
    string EdgeId,
    string SourceNodeId,
    string TargetNodeId,
    string? ConditionExpression,
    string? Label)
{
    public static WorkflowEdgeDto FromDomain(WorkflowEdge edge) =>
        new(edge.EdgeId, edge.SourceNodeId, edge.TargetNodeId, edge.ConditionExpression, edge.Label);

    public WorkflowEdge ToDomain() =>
        new(EdgeId, SourceNodeId, TargetNodeId, ConditionExpression, Label);
}

public sealed record WorkflowSummaryResponse(
    Guid Id,
    string Name,
    string Description,
    string Status,
    int Version,
    int NodeCount,
    int EdgeCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static WorkflowSummaryResponse FromDomain(Workflow workflow) =>
        new(
            workflow.Id,
            workflow.Name,
            workflow.Description,
            workflow.Status.ToString(),
            workflow.Version,
            workflow.Nodes.Count,
            workflow.Edges.Count,
            workflow.CreatedAtUtc,
            workflow.UpdatedAtUtc);
}

public sealed record WorkflowDetailResponse(
    Guid Id,
    string Name,
    string Description,
    string Status,
    int Version,
    IReadOnlyList<WorkflowNodeDto> Nodes,
    IReadOnlyList<WorkflowEdgeDto> Edges,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static WorkflowDetailResponse FromDomain(Workflow workflow) =>
        new(
            workflow.Id,
            workflow.Name,
            workflow.Description,
            workflow.Status.ToString(),
            workflow.Version,
            workflow.Nodes.Select(WorkflowNodeDto.FromDomain).ToList(),
            workflow.Edges.Select(WorkflowEdgeDto.FromDomain).ToList(),
            workflow.CreatedAtUtc,
            workflow.UpdatedAtUtc);
}

// 1. List Workflows Slice
public sealed record ListWorkflowsQuery : IQuery<IReadOnlyList<WorkflowSummaryResponse>>;

public sealed class ListWorkflowsHandler(IWorkflowRepository repository)
    : IQueryHandler<ListWorkflowsQuery, IReadOnlyList<WorkflowSummaryResponse>>
{
    public async Task<Result<IReadOnlyList<WorkflowSummaryResponse>>> HandleAsync(
        ListWorkflowsQuery query,
        CancellationToken cancellationToken = default)
    {
        var workflows = await repository.ListAsync(cancellationToken);
        IReadOnlyList<WorkflowSummaryResponse> response = workflows
            .Select(WorkflowSummaryResponse.FromDomain)
            .ToList();
        return Result.Success(response);
    }
}

// 2. Get Workflow Detail Slice
public sealed record GetWorkflowByIdQuery(Guid Id) : IQuery<WorkflowDetailResponse>;

public sealed class GetWorkflowByIdHandler(IWorkflowRepository repository)
    : IQueryHandler<GetWorkflowByIdQuery, WorkflowDetailResponse>
{
    public async Task<Result<WorkflowDetailResponse>> HandleAsync(
        GetWorkflowByIdQuery query,
        CancellationToken cancellationToken = default)
    {
        var workflow = await repository.GetByIdAsync(query.Id, cancellationToken);
        if (workflow is null)
        {
            return Result.Failure<WorkflowDetailResponse>(WorkflowErrors.NotFound(query.Id));
        }

        return Result.Success(WorkflowDetailResponse.FromDomain(workflow));
    }
}

// 3. Create Workflow Slice
public sealed record CreateWorkflowCommand(
    string Name,
    string Description,
    IReadOnlyList<WorkflowNodeDto>? Nodes,
    IReadOnlyList<WorkflowEdgeDto>? Edges) : ICommand<WorkflowDetailResponse>;

public sealed class CreateWorkflowValidator : AbstractValidator<CreateWorkflowCommand>
{
    public CreateWorkflowValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Description).MaximumLength(1000);
    }
}

public sealed class CreateWorkflowHandler(
    IWorkflowRepository repository,
    IValidator<CreateWorkflowCommand> validator)
    : ICommandHandler<CreateWorkflowCommand, WorkflowDetailResponse>
{
    public async Task<Result<WorkflowDetailResponse>> HandleAsync(
        CreateWorkflowCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            var first = validation.Errors[0];
            return Result.Failure<WorkflowDetailResponse>(
                Error.Validation($"Workflows.{first.PropertyName}", first.ErrorMessage));
        }

        var domainNodes = command.Nodes?.Select(n => n.ToDomain()).ToList();
        var domainEdges = command.Edges?.Select(e => e.ToDomain()).ToList();

        var workflowResult = Workflow.Create(
            command.Name,
            command.Description,
            domainNodes,
            domainEdges);

        if (workflowResult.IsFailure)
        {
            return Result.Failure<WorkflowDetailResponse>(workflowResult.Error);
        }

        await repository.AddAsync(workflowResult.Value, cancellationToken);
        return Result.Success(WorkflowDetailResponse.FromDomain(workflowResult.Value));
    }
}

// 4. Update Workflow Graph Slice
public sealed record UpdateWorkflowGraphCommand(
    Guid Id,
    string? Name,
    string? Description,
    string? Status,
    IReadOnlyList<WorkflowNodeDto> Nodes,
    IReadOnlyList<WorkflowEdgeDto> Edges) : ICommand<WorkflowDetailResponse>;

public sealed class UpdateWorkflowGraphHandler(IWorkflowRepository repository)
    : ICommandHandler<UpdateWorkflowGraphCommand, WorkflowDetailResponse>
{
    public async Task<Result<WorkflowDetailResponse>> HandleAsync(
        UpdateWorkflowGraphCommand command,
        CancellationToken cancellationToken = default)
    {
        var workflow = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (workflow is null)
        {
            return Result.Failure<WorkflowDetailResponse>(WorkflowErrors.NotFound(command.Id));
        }

        WorkflowStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(command.Status) &&
            Enum.TryParse<WorkflowStatus>(command.Status, true, out var statusVal))
        {
            parsedStatus = statusVal;
        }

        var domainNodes = command.Nodes.Select(n => n.ToDomain()).ToList();
        var domainEdges = command.Edges.Select(e => e.ToDomain()).ToList();

        var updateResult = workflow.UpdateGraph(
            command.Name,
            command.Description,
            parsedStatus,
            domainNodes,
            domainEdges);

        if (updateResult.IsFailure)
        {
            return Result.Failure<WorkflowDetailResponse>(updateResult.Error);
        }

        await repository.UpdateAsync(workflow, cancellationToken);
        return Result.Success(WorkflowDetailResponse.FromDomain(workflow));
    }
}
