using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.Executions;
using Orchestrator.Domain.Workflows;

namespace Orchestrator.Application.Features.Executions;

public sealed record NodeExecutionStepDto(
    string NodeId,
    string NodeLabel,
    string Status,
    string? InputSnapshot,
    string? OutputSnapshot,
    string? ErrorMessage,
    int PromptTokens,
    int CompletionTokens,
    long DurationMs,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? ToolName = null,
    string? ToolCategory = null,
    string? ToolRiskLevel = null,
    int? OriginalOutputTokens = null,
    bool IsOutputTruncated = false,
    string? PaginationCursor = null,
    string? ApprovedBy = null,
    DateTimeOffset? ApprovedAtUtc = null)
{
    public static NodeExecutionStepDto FromDomain(NodeExecutionStep step) =>
        new(
            step.NodeId,
            step.NodeLabel,
            step.Status.ToString(),
            step.InputSnapshot,
            step.OutputSnapshot,
            step.ErrorMessage,
            step.PromptTokens,
            step.CompletionTokens,
            step.DurationMs,
            step.StartedAtUtc,
            step.CompletedAtUtc,
            step.ToolName,
            step.ToolCategory,
            step.ToolRiskLevel,
            step.OriginalOutputTokens,
            step.IsOutputTruncated,
            step.PaginationCursor,
            step.ApprovedBy,
            step.ApprovedAtUtc);
}

public sealed record WorkflowRunResponse(
    Guid Id,
    Guid WorkflowId,
    string WorkflowName,
    string Status,
    string InputPayload,
    string? FinalOutput,
    string? ErrorMessage,
    string TriggeredBy,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyList<NodeExecutionStepDto> Steps)
{
    public static WorkflowRunResponse FromDomain(WorkflowRun run) =>
        new(
            run.Id,
            run.WorkflowId,
            run.WorkflowName,
            run.Status.ToString(),
            run.InputPayload,
            run.FinalOutput,
            run.ErrorMessage,
            run.TriggeredBy,
            run.CreatedAtUtc,
            run.StartedAtUtc,
            run.CompletedAtUtc,
            run.Steps.Select(NodeExecutionStepDto.FromDomain).ToList());
}

public sealed record StartWorkflowRunAcceptedResponse(
    Guid RunId,
    Guid WorkflowId,
    string Status,
    string StreamUrl);

// 1. Start Workflow Run Slice
public sealed record StartWorkflowRunCommand(
    Guid WorkflowId,
    string InputPayload) : ICommand<StartWorkflowRunAcceptedResponse>;

public sealed class StartWorkflowRunHandler(
    IWorkflowRepository workflowRepository,
    IWorkflowRunRepository runRepository,
    IWorkflowExecutionQueue executionQueue,
    ICurrentUserContext currentUser)
    : ICommandHandler<StartWorkflowRunCommand, StartWorkflowRunAcceptedResponse>
{
    public async Task<Result<StartWorkflowRunAcceptedResponse>> HandleAsync(
        StartWorkflowRunCommand command,
        CancellationToken cancellationToken = default)
    {
        var workflow = await workflowRepository.GetByIdAsync(command.WorkflowId, cancellationToken);
        if (workflow is null)
        {
            return Result.Failure<StartWorkflowRunAcceptedResponse>(WorkflowErrors.NotFound(command.WorkflowId));
        }

        var run = WorkflowRun.Create(
            workflow.Id,
            workflow.Name,
            command.InputPayload,
            currentUser.UserName);

        await runRepository.AddAsync(run, cancellationToken);
        await executionQueue.EnqueueAsync(run.Id, cancellationToken);

        var accepted = new StartWorkflowRunAcceptedResponse(
            run.Id,
            workflow.Id,
            run.Status.ToString(),
            $"/api/v1/runs/{run.Id}/stream");

        return Result.Success(accepted);
    }
}

// 2. Get Workflow Run Status Slice
public sealed record GetWorkflowRunByIdQuery(Guid RunId) : IQuery<WorkflowRunResponse>;

public sealed class GetWorkflowRunByIdHandler(IWorkflowRunRepository runRepository)
    : IQueryHandler<GetWorkflowRunByIdQuery, WorkflowRunResponse>
{
    public async Task<Result<WorkflowRunResponse>> HandleAsync(
        GetWorkflowRunByIdQuery query,
        CancellationToken cancellationToken = default)
    {
        var run = await runRepository.GetByIdAsync(query.RunId, cancellationToken);
        if (run is null)
        {
            return Result.Failure<WorkflowRunResponse>(ExecutionErrors.NotFound(query.RunId));
        }

        return Result.Success(WorkflowRunResponse.FromDomain(run));
    }
}

// 3. List Workflow Runs Slice
public sealed record ListWorkflowRunsQuery(Guid? WorkflowId = null) : IQuery<IReadOnlyList<WorkflowRunResponse>>;

public sealed class ListWorkflowRunsHandler(IWorkflowRunRepository runRepository)
    : IQueryHandler<ListWorkflowRunsQuery, IReadOnlyList<WorkflowRunResponse>>
{
    public async Task<Result<IReadOnlyList<WorkflowRunResponse>>> HandleAsync(
        ListWorkflowRunsQuery query,
        CancellationToken cancellationToken = default)
    {
        var runs = await runRepository.ListAsync(query.WorkflowId, cancellationToken);
        IReadOnlyList<WorkflowRunResponse> response = runs.Select(WorkflowRunResponse.FromDomain).ToList();
        return Result.Success(response);
    }
}

// 4. Resolve HITL Step Approval Slice (Approve or Reject WaitingForApproval Step)
public sealed record ResolveStepApprovalCommand(
    Guid RunId,
    string NodeId,
    bool Approved,
    string? Comment = null) : ICommand<WorkflowRunResponse>;

public sealed class ResolveStepApprovalHandler(
    IWorkflowRunRepository runRepository,
    IWorkflowApprovalGate approvalGate,
    ICurrentUserContext currentUser)
    : ICommandHandler<ResolveStepApprovalCommand, WorkflowRunResponse>
{
    public async Task<Result<WorkflowRunResponse>> HandleAsync(
        ResolveStepApprovalCommand command,
        CancellationToken cancellationToken = default)
    {
        var run = await runRepository.GetByIdAsync(command.RunId, cancellationToken);
        if (run is null)
        {
            return Result.Failure<WorkflowRunResponse>(ExecutionErrors.NotFound(command.RunId));
        }

        var resolved = approvalGate.TryResolveApproval(
            command.RunId,
            command.NodeId,
            command.Approved,
            currentUser.UserName,
            command.Comment);

        if (!resolved)
        {
            return Result.Failure<WorkflowRunResponse>(
                ExecutionErrors.ApprovalNotPending(command.RunId, command.NodeId));
        }

        return Result.Success(WorkflowRunResponse.FromDomain(run));
    }
}
