using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.Executions;
using Orchestrator.Domain.Workflows;

namespace Orchestrator.Infrastructure.ExecutionEngine;

public sealed class WorkflowExecutionWorker(
    IWorkflowExecutionQueue queue,
    IWorkflowEventStream eventStream,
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

            var runningStep = new NodeExecutionStep(
                NodeId: node.NodeId,
                NodeLabel: node.Label,
                Status: ExecutionStatus.Running,
                InputSnapshot: currentContextOutput,
                OutputSnapshot: null,
                ErrorMessage: null,
                PromptTokens: 0,
                CompletionTokens: 0,
                DurationMs: 0,
                StartedAtUtc: startedAt,
                CompletedAtUtc: null);

            run.UpsertStep(runningStep);
            await runRepository.UpdateAsync(run, cancellationToken);

            eventStream.Publish(new ExecutionStreamEvent(
                EventType: "node.started",
                RunId: run.Id,
                NodeId: node.NodeId,
                NodeLabel: node.Label,
                Status: ExecutionStatus.Running.ToString(),
                OutputChunk: $"Node '{node.Label}' ({node.Type}) started processing.",
                DurationMs: 0,
                TimestampUtc: DateTimeOffset.UtcNow));

            // Simulate streaming chunks from Microsoft.Extensions.AI / Agent Framework executor
            var chunks = await ExecuteNodeSimulationAsync(agentRepository, node, currentContextOutput, cancellationToken);
            var accumulatedOutput = string.Empty;

            foreach (var chunk in chunks)
            {
                await Task.Delay(180, cancellationToken);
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

            stepWatch.Stop();
            currentContextOutput = accumulatedOutput;

            var completedStep = runningStep with
            {
                Status = ExecutionStatus.Succeeded,
                OutputSnapshot = accumulatedOutput,
                PromptTokens = 140,
                CompletionTokens = 260,
                DurationMs = stepWatch.ElapsedMilliseconds,
                CompletedAtUtc = DateTimeOffset.UtcNow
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

    private static async Task<IReadOnlyList<string>> ExecuteNodeSimulationAsync(
        IAgentRepository agentRepository,
        WorkflowNode node,
        string previousOutput,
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

        return
        [
            $"[{agentName} ({modelBadge})] Analyzing context... ",
            $"Executing instruction: '{node.PromptTemplate ?? "Standard agent step"}'. ",
            "Verified invariants and produced structured output artifact."
        ];
    }
}
