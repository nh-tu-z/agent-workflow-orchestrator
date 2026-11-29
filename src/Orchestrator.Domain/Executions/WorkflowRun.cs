using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.Executions;

public enum ExecutionStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4,
    WaitingForApproval = 5
}

public sealed record NodeExecutionStep(
    string NodeId,
    string NodeLabel,
    ExecutionStatus Status,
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
    DateTimeOffset? ApprovedAtUtc = null);

public static class ExecutionErrors
{
    public static Error NotFound(Guid runId) =>
        Error.NotFound("Executions.NotFound", $"Workflow run with ID '{runId}' was not found.");

    public static Error ApprovalNotPending(Guid runId, string nodeId) =>
        Error.Validation("Executions.ApprovalNotPending", $"Workflow run '{runId}' has no pending approval for node '{nodeId}'.");
}

public sealed class WorkflowRun : AggregateRoot<Guid>
{
    private readonly List<NodeExecutionStep> _steps = [];

    private WorkflowRun()
    {
    }

    private WorkflowRun(
        Guid id,
        Guid workflowId,
        string workflowName,
        string inputPayload,
        string triggeredBy) : base(id)
    {
        WorkflowId = workflowId;
        WorkflowName = workflowName;
        InputPayload = inputPayload;
        TriggeredBy = triggeredBy;
        Status = ExecutionStatus.Queued;
    }

    public Guid WorkflowId { get; private set; }
    public string WorkflowName { get; private set; } = string.Empty;
    public ExecutionStatus Status { get; private set; }
    public string InputPayload { get; private set; } = string.Empty;
    public string? FinalOutput { get; private set; }
    public string? ErrorMessage { get; private set; }
    public string TriggeredBy { get; private set; } = "anonymous";
    public DateTimeOffset? StartedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }
    public IReadOnlyList<NodeExecutionStep> Steps => _steps.AsReadOnly();

    public static WorkflowRun Create(
        Guid workflowId,
        string workflowName,
        string inputPayload,
        string triggeredBy = "anonymous")
    {
        return new WorkflowRun(
            Guid.NewGuid(),
            workflowId,
            workflowName,
            string.IsNullOrWhiteSpace(inputPayload) ? "{}" : inputPayload,
            triggeredBy);
    }

    public void MarkRunning()
    {
        Status = ExecutionStatus.Running;
        StartedAtUtc ??= DateTimeOffset.UtcNow;
        Touch();
    }

    public void MarkWaitingForApproval()
    {
        Status = ExecutionStatus.WaitingForApproval;
        Touch();
    }

    public void UpsertStep(NodeExecutionStep step)
    {
        var existingIndex = _steps.FindIndex(s => string.Equals(s.NodeId, step.NodeId, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            _steps[existingIndex] = step;
        }
        else
        {
            _steps.Add(step);
        }

        Touch();
    }

    public void MarkSucceeded(string? finalOutput)
    {
        Status = ExecutionStatus.Succeeded;
        FinalOutput = finalOutput;
        CompletedAtUtc = DateTimeOffset.UtcNow;
        Touch();
    }

    public void MarkFailed(string errorMessage)
    {
        Status = ExecutionStatus.Failed;
        ErrorMessage = errorMessage;
        CompletedAtUtc = DateTimeOffset.UtcNow;
        Touch();
    }
}
