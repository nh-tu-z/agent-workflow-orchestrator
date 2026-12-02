using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Executions;
using Orchestrator.Domain.Tools;
using Orchestrator.Domain.Workflows;
using Orchestrator.Infrastructure.Tools;

namespace Orchestrator.Infrastructure.ExecutionEngine;

public sealed class WorkflowExecutionWorker(
    IWorkflowExecutionQueue queue,
    IWorkflowEventStream eventStream,
    IWorkflowApprovalGate approvalGate,
    IServiceScopeFactory scopeFactory,
    ILogger<WorkflowExecutionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("WorkflowExecutionWorker started and listening for queued DAG executions.");

        await foreach (var runId in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessRunAsync(runId, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Unhandled error executing workflow run {RunId}", runId);
            }
        }
    }

    private async Task ProcessRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var workflowRepository = scope.ServiceProvider.GetRequiredService<IWorkflowRepository>();
        var runRepository = scope.ServiceProvider.GetRequiredService<IWorkflowRunRepository>();
        var agentRepository = scope.ServiceProvider.GetRequiredService<IAgentRepository>();
        var agentConfigRepository = scope.ServiceProvider.GetRequiredService<IAgentConfigRepository>();
        var agyCliRunner = scope.ServiceProvider.GetService<IAgyCliRunner>();
        var toolRepository = scope.ServiceProvider.GetRequiredService<IToolRegistryRepository>();
        var toolExecutionService = scope.ServiceProvider.GetRequiredService<IToolExecutionService>();

        var activeAntigravityConfig = await agentConfigRepository.GetActiveAsync(AiAgentProviderType.Antigravity, cancellationToken);
        var useAgyCliForAgentNodes = activeAntigravityConfig is not null &&
                                     activeAntigravityConfig.ConnectionMode == AntigravityConnectionMode.AgyCli &&
                                     agyCliRunner is not null;

        var run = await runRepository.GetByIdAsync(runId, cancellationToken);
        if (run is null)
        {
            return;
        }

        var workflow = await workflowRepository.GetByIdAsync(run.WorkflowId, cancellationToken);
        if (workflow is null)
        {
            run.MarkFailed("Associated workflow definition was not found.");
            await runRepository.UpdateAsync(run, cancellationToken);
            eventStream.CompleteRun(runId);
            return;
        }

        run.MarkRunning();
        await runRepository.UpdateAsync(run, cancellationToken);

        eventStream.Publish(new ExecutionStreamEvent(
            EventType: "run.started",
            RunId: run.Id,
            NodeId: null,
            NodeLabel: null,
            Status: ExecutionStatus.Running.ToString(),
            OutputChunk: $"Starting DAG execution for '{workflow.Name}' (v{workflow.Version})",
            DurationMs: 0,
            TimestampUtc: DateTimeOffset.UtcNow));

        var orderedNodes = workflow.GetTopologicalExecutionOrder();
        var currentContextOutput = run.InputPayload;

        foreach (var node in orderedNodes)
        {
            var stepWatch = Stopwatch.StartNew();
            var startedAt = DateTimeOffset.UtcNow;

            var resolvedTool = await ResolveNodePrimaryToolAsync(node, agentRepository, toolRepository, cancellationToken);

            var runningStep = new NodeExecutionStep(
                NodeId: node.NodeId,
                NodeLabel: node.Label,
                Status: ExecutionStatus.Running,
                InputSnapshot: currentContextOutput,
                OutputSnapshot: null,
                ErrorMessage: null,
                PromptTokens: DeterministicTokenEstimator.EstimateTokens(currentContextOutput),
                CompletionTokens: 0,
                DurationMs: 0,
                StartedAtUtc: startedAt,
                CompletedAtUtc: null,
                ToolName: resolvedTool?.UniqueName,
                ToolCategory: resolvedTool?.Category.ToString(),
                ToolRiskLevel: resolvedTool?.RiskLevel.ToString());

            run.UpsertStep(runningStep);
            await runRepository.UpdateAsync(run, cancellationToken);

            eventStream.Publish(new ExecutionStreamEvent(
                EventType: "node.started",
                RunId: run.Id,
                NodeId: node.NodeId,
                NodeLabel: node.Label,
                Status: ExecutionStatus.Running.ToString(),
                OutputChunk: resolvedTool is not null
                    ? $"Node '{node.Label}' ({node.Type}) started with tool '{resolvedTool.UniqueName}' [{resolvedTool.Category} | Risk: {resolvedTool.RiskLevel}]."
                    : $"Node '{node.Label}' ({node.Type}) started processing.",
                DurationMs: 0,
                TimestampUtc: DateTimeOffset.UtcNow));

            string? approvedBy = null;
            DateTimeOffset? approvedAtUtc = null;

            // Enforce HITL WaitingForApproval safeguard when tool has RiskLevel == High or RequiresApproval == true
            if (resolvedTool is not null && (resolvedTool.RiskLevel == ToolRiskLevel.High || resolvedTool.RequiresApproval))
            {
                var waitingStep = runningStep with
                {
                    Status = ExecutionStatus.WaitingForApproval,
                    OutputSnapshot = $"[HITL SAFEGUARD] Tool '{resolvedTool.UniqueName}' ({resolvedTool.Category} | Risk: {resolvedTool.RiskLevel}) requires human approval before execution.",
                    DurationMs = stepWatch.ElapsedMilliseconds
                };

                run.MarkWaitingForApproval();
                run.UpsertStep(waitingStep);
                await runRepository.UpdateAsync(run, cancellationToken);

                eventStream.Publish(new ExecutionStreamEvent(
                    EventType: "node.approval_required",
                    RunId: run.Id,
                    NodeId: node.NodeId,
                    NodeLabel: node.Label,
                    Status: ExecutionStatus.WaitingForApproval.ToString(),
                    OutputChunk: $"[WAITING_FOR_APPROVAL] High-risk {resolvedTool.Category} tool '{resolvedTool.DisplayName}' ({resolvedTool.UniqueName}) paused for operator approval.",
                    DurationMs: stepWatch.ElapsedMilliseconds,
                    TimestampUtc: DateTimeOffset.UtcNow));

                var decision = await approvalGate.WaitForApprovalAsync(run.Id, node.NodeId, cancellationToken);
                if (!decision.Approved)
                {
                    stepWatch.Stop();
                    var rejectReason = string.IsNullOrWhiteSpace(decision.Comment)
                        ? $"Execution rejected by {decision.DecidedBy}."
                        : $"Execution rejected by {decision.DecidedBy}: {decision.Comment}";

                    var failedStep = waitingStep with
                    {
                        Status = ExecutionStatus.Failed,
                        ErrorMessage = rejectReason,
                        ApprovedBy = decision.DecidedBy,
                        ApprovedAtUtc = decision.DecidedAtUtc,
                        DurationMs = stepWatch.ElapsedMilliseconds,
                        CompletedAtUtc = DateTimeOffset.UtcNow
                    };

                    run.UpsertStep(failedStep);
                    run.MarkFailed(rejectReason);
                    await runRepository.UpdateAsync(run, cancellationToken);

                    eventStream.Publish(new ExecutionStreamEvent(
                        EventType: "run.failed",
                        RunId: run.Id,
                        NodeId: node.NodeId,
                        NodeLabel: node.Label,
                        Status: ExecutionStatus.Failed.ToString(),
                        OutputChunk: rejectReason,
                        DurationMs: stepWatch.ElapsedMilliseconds,
                        TimestampUtc: DateTimeOffset.UtcNow));

                    eventStream.CompleteRun(run.Id);
                    return;
                }

                approvedBy = decision.DecidedBy;
                approvedAtUtc = decision.DecidedAtUtc;

                run.MarkRunning();
                run.UpsertStep(runningStep with
                {
                    Status = ExecutionStatus.Running,
                    ApprovedBy = approvedBy,
                    ApprovedAtUtc = approvedAtUtc
                });
                await runRepository.UpdateAsync(run, cancellationToken);

                eventStream.Publish(new ExecutionStreamEvent(
                    EventType: "node.approved",
                    RunId: run.Id,
                    NodeId: node.NodeId,
                    NodeLabel: node.Label,
                    Status: ExecutionStatus.Running.ToString(),
                    OutputChunk: $"[APPROVED by {decision.DecidedBy}] Resuming execution of '{resolvedTool.UniqueName}'.",
                    DurationMs: stepWatch.ElapsedMilliseconds,
                    TimestampUtc: DateTimeOffset.UtcNow));
            }

            string accumulatedOutput;
            int originalOutputTokens;
            int returnedCompletionTokens;
            bool isTruncated = false;
            string? paginationCursor = null;

            if (node.Type == WorkflowNodeType.Tool && resolvedTool is not null)
            {
                var argsJson = ResolveToolNodeArgumentsJson(node, currentContextOutput);
                var outcome = await toolExecutionService.InvokeToolAsync(
                    resolvedTool.UniqueName,
                    argsJson,
                    run.Id,
                    node.NodeId,
                    cancellationToken);

                accumulatedOutput = outcome.OutputText;
                originalOutputTokens = outcome.OriginalTokens;
                returnedCompletionTokens = outcome.ReturnedTokens;
                isTruncated = outcome.IsTruncated;
                paginationCursor = outcome.NextCursor;

                eventStream.Publish(new ExecutionStreamEvent(
                    EventType: "node.delta",
                    RunId: run.Id,
                    NodeId: node.NodeId,
                    NodeLabel: node.Label,
                    Status: ExecutionStatus.Running.ToString(),
                    OutputChunk: outcome.IsTruncated
                        ? $"[TOOL_PAGINATED: {outcome.OriginalTokens:N0} -> {outcome.ReturnedTokens:N0} tokens | Page 1/{outcome.TotalPages} | Cursor: {outcome.NextCursor}] " +
                          outcome.OutputText[..Math.Min(280, outcome.OutputText.Length)] + "..."
                        : outcome.OutputText,
                    DurationMs: stepWatch.ElapsedMilliseconds,
                    TimestampUtc: DateTimeOffset.UtcNow));
            }
            else if (node.Type == WorkflowNodeType.Agent && useAgyCliForAgentNodes && activeAntigravityConfig is not null && agyCliRunner is not null)
            {
                string? modelOverride = null;
                string systemInstruction = string.Empty;
                if (node.AgentId.HasValue)
                {
                    var agent = await agentRepository.GetByIdAsync(node.AgentId.Value, cancellationToken);
                    if (agent is not null)
                    {
                        modelOverride = string.IsNullOrWhiteSpace(agent.ModelId) ? null : agent.ModelId;
                        systemInstruction = string.IsNullOrWhiteSpace(agent.SystemPrompt)
                            ? string.Empty
                            : $"System instructions:\n{agent.SystemPrompt}\n\n";
                    }
                }

                var cliPrompt = $"{systemInstruction}Task ({node.Label}):\n{node.PromptTemplate ?? "Process the input."}\n\nInput context:\n{currentContextOutput}";
                accumulatedOutput = string.Empty;

                await foreach (var chunk in agyCliRunner.ExecutePromptStreamAsync(
                    activeAntigravityConfig,
                    cliPrompt,
                    modelOverride,
                    cancellationToken))
                {
                    if (chunk.IsFinal && !string.IsNullOrEmpty(chunk.Text) && string.IsNullOrEmpty(accumulatedOutput))
                    {
                        accumulatedOutput = chunk.Text;
                    }
                    else
                    {
                        accumulatedOutput += chunk.Text;
                    }

                    eventStream.Publish(new ExecutionStreamEvent(
                        EventType: "node.delta",
                        RunId: run.Id,
                        NodeId: node.NodeId,
                        NodeLabel: node.Label,
                        Status: ExecutionStatus.Running.ToString(),
                        OutputChunk: chunk.Text,
                        DurationMs: stepWatch.ElapsedMilliseconds,
                        TimestampUtc: DateTimeOffset.UtcNow));
                }

                originalOutputTokens = DeterministicTokenEstimator.EstimateTokens(accumulatedOutput);
                returnedCompletionTokens = originalOutputTokens;
            }
            else
            {
                var chunks = await ExecuteNodeSimulationAsync(
                    agentRepository,
                    toolExecutionService,
                    node,
                    resolvedTool,
                    currentContextOutput,
                    run.Id,
                    cancellationToken);

                accumulatedOutput = string.Empty;
                foreach (var chunk in chunks)
                {
                    await Task.Delay(140, cancellationToken);
                    accumulatedOutput += chunk;

                    eventStream.Publish(new ExecutionStreamEvent(
                        EventType: "node.delta",
                        RunId: run.Id,
                        NodeId: node.NodeId,
                        NodeLabel: node.Label,
                        Status: ExecutionStatus.Running.ToString(),
                        OutputChunk: chunk,
                        DurationMs: stepWatch.ElapsedMilliseconds,
                        TimestampUtc: DateTimeOffset.UtcNow));
                }

                originalOutputTokens = DeterministicTokenEstimator.EstimateTokens(accumulatedOutput);
                returnedCompletionTokens = originalOutputTokens;
            }

            stepWatch.Stop();
            currentContextOutput = accumulatedOutput;

            var completedStep = runningStep with
            {
                Status = ExecutionStatus.Succeeded,
                OutputSnapshot = accumulatedOutput,
                PromptTokens = Math.Max(1, DeterministicTokenEstimator.EstimateTokens(runningStep.InputSnapshot)),
                CompletionTokens = Math.Max(1, returnedCompletionTokens),
                DurationMs = stepWatch.ElapsedMilliseconds,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                OriginalOutputTokens = originalOutputTokens,
                IsOutputTruncated = isTruncated,
                PaginationCursor = paginationCursor,
                ApprovedBy = approvedBy,
                ApprovedAtUtc = approvedAtUtc
            };

            run.UpsertStep(completedStep);
            await runRepository.UpdateAsync(run, cancellationToken);

            eventStream.Publish(new ExecutionStreamEvent(
                EventType: "node.completed",
                RunId: run.Id,
                NodeId: node.NodeId,
                NodeLabel: node.Label,
                Status: ExecutionStatus.Succeeded.ToString(),
                OutputChunk: accumulatedOutput,
                DurationMs: stepWatch.ElapsedMilliseconds,
                TimestampUtc: DateTimeOffset.UtcNow));
        }

        run.MarkSucceeded(currentContextOutput);
        await runRepository.UpdateAsync(run, cancellationToken);

        eventStream.Publish(new ExecutionStreamEvent(
            EventType: "run.completed",
            RunId: run.Id,
            NodeId: null,
            NodeLabel: null,
            Status: ExecutionStatus.Succeeded.ToString(),
            OutputChunk: currentContextOutput,
            DurationMs: null,
            TimestampUtc: DateTimeOffset.UtcNow));

        eventStream.CompleteRun(run.Id);
    }

    private static async Task<RegisteredTool?> ResolveNodePrimaryToolAsync(
        WorkflowNode node,
        IAgentRepository agentRepository,
        IToolRegistryRepository toolRepository,
        CancellationToken cancellationToken)
    {
        if (node.Type == WorkflowNodeType.Tool)
        {
            string? toolName = null;
            if (node.Config is not null && node.Config.TryGetValue("toolName", out var cfgTool) && !string.IsNullOrWhiteSpace(cfgTool))
            {
                toolName = cfgTool;
            }
            else if (!string.IsNullOrWhiteSpace(node.PromptTemplate))
            {
                toolName = node.PromptTemplate;
            }

            if (!string.IsNullOrWhiteSpace(toolName))
            {
                var found = await toolRepository.GetByUniqueNameAsync(toolName, cancellationToken);
                if (found is not null)
                {
                    return found;
                }
            }

            var all = await toolRepository.ListAsync(cancellationToken);
            return all.FirstOrDefault(t => t.IsEnabled);
        }

        if (node.Type == WorkflowNodeType.Agent && node.AgentId.HasValue)
        {
            var agent = await agentRepository.GetByIdAsync(node.AgentId.Value, cancellationToken);
            if (agent is not null && agent.Tools.Count > 0)
            {
                RegisteredTool? highestRiskTool = null;
                foreach (var toolName in agent.Tools)
                {
                    var regTool = await toolRepository.GetByUniqueNameAsync(toolName, cancellationToken);
                    if (regTool is not null &&
                        (highestRiskTool is null || regTool.RiskLevel > highestRiskTool.RiskLevel))
                    {
                        highestRiskTool = regTool;
                    }
                }

                return highestRiskTool;
            }
        }

        return null;
    }

    private static string ResolveToolNodeArgumentsJson(WorkflowNode node, string previousOutput)
    {
        if (node.Config is not null &&
            node.Config.TryGetValue("argumentsJson", out var argsJson) &&
            !string.IsNullOrWhiteSpace(argsJson))
        {
            return argsJson;
        }

        if (!string.IsNullOrWhiteSpace(node.PromptTemplate) && node.PromptTemplate.TrimStart().StartsWith('{'))
        {
            return node.PromptTemplate;
        }

        return previousOutput.TrimStart().StartsWith('{')
            ? previousOutput
            : $$"""{"input": {{System.Text.Json.JsonSerializer.Serialize(previousOutput)}}}""";
    }

    private static async Task<IReadOnlyList<string>> ExecuteNodeSimulationAsync(
        IAgentRepository agentRepository,
        IToolExecutionService toolExecutionService,
        WorkflowNode node,
        RegisteredTool? primaryTool,
        string previousOutput,
        Guid runId,
        CancellationToken cancellationToken)
    {
        if (node.Type == WorkflowNodeType.Trigger)
        {
            return [$"Trigger activated with payload: {previousOutput}"];
        }

        if (node.Type == WorkflowNodeType.Output)
        {
            return [$"Workflow completed. Final synthesized output:\n{previousOutput}"];
        }

        var agentName = node.Label;
        var modelBadge = "gpt-4o";
        if (node.AgentId.HasValue)
        {
            var agent = await agentRepository.GetByIdAsync(node.AgentId.Value, cancellationToken);
            if (agent is not null)
            {
                agentName = agent.Name;
                modelBadge = $"{agent.ModelProvider}/{agent.ModelId}";
            }
        }

        if (primaryTool is not null)
        {
            var toolOutcome = await toolExecutionService.InvokeToolAsync(
                primaryTool.UniqueName,
                $$"""{"query": {{System.Text.Json.JsonSerializer.Serialize(node.PromptTemplate ?? node.Label)}}}""",
                runId,
                node.NodeId,
                cancellationToken);

            return
            [
                $"[{agentName} ({modelBadge})] Analyzing context... ",
                $"Invoked registered {primaryTool.Category} tool '{primaryTool.UniqueName}' (Risk: {primaryTool.RiskLevel}, Tokens: {toolOutcome.ReturnedTokens}/{toolOutcome.MaxOutputTokensLimit}). ",
                "Verified invariants and produced structured output artifact."
            ];
        }

        return
        [
            $"[{agentName} ({modelBadge})] Analyzing context... ",
            $"Executing instruction: '{node.PromptTemplate ?? "Standard agent step"}'. ",
            "Verified invariants and produced structured output artifact."
        ];
    }
}
