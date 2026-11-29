using System.Collections.Concurrent;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Agents;
using Orchestrator.Domain.Executions;
using Orchestrator.Domain.Workflows;

namespace Orchestrator.Infrastructure.Persistence;

public sealed class InMemoryDataStore
{
    public ConcurrentDictionary<Guid, AgentConnectionConfig> AgentConfigs { get; } = new();
    public ConcurrentDictionary<Guid, Agent> Agents { get; } = new();
    public ConcurrentDictionary<Guid, Workflow> Workflows { get; } = new();
    public ConcurrentDictionary<Guid, WorkflowRun> Runs { get; } = new();

    public InMemoryDataStore()
    {
        SeedInitialData();
    }

    private void SeedInitialData()
    {
        var plannerAgent = Agent.Create(
            name: "Architect Planner Agent",
            role: "Lead Solution Architect",
            description: "Decomposes complex user objectives into structured DAG tasks and execution milestones.",
            modelProvider: "OpenAI",
            modelId: "gpt-4o",
            systemPrompt: "You are a senior software and AI systems architect. Break down requests into clear, verifiable steps.",
            temperature: 0.2,
            maxTokens: 4096,
            tools: ["web_search", "schema_validator"]).Value;

        var researcherAgent = Agent.Create(
            name: "Deep Research Agent",
            role: "Technical Knowledge Synthesizer",
            description: "Performs multi-source documentation lookup, code synthesis, and citation verification.",
            modelProvider: "Anthropic",
            modelId: "claude-3-7-sonnet",
            systemPrompt: "You are an expert technical researcher. Always ground findings in official documentation and industry benchmarks.",
            temperature: 0.3,
            maxTokens: 8192,
            tools: ["doc_retriever", "code_analyzer"]).Value;

        var reviewerAgent = Agent.Create(
            name: "Quality & Security Critic",
            role: "Automated QA & Guardrail Reviewer",
            description: "Audits generated artifacts for security compliance, performance bottlenecks, and edge cases.",
            modelProvider: "Google",
            modelId: "gemini-2.5-pro",
            systemPrompt: "Review outputs critically against OWASP, Clean Architecture, and production reliability standards.",
            temperature: 0.1,
            maxTokens: 4096,
            tools: ["security_scanner", "policy_checker"]).Value;

        Agents[plannerAgent.Id] = plannerAgent;
        Agents[researcherAgent.Id] = researcherAgent;
        Agents[reviewerAgent.Id] = reviewerAgent;

        var nodes = new List<WorkflowNode>
        {
            new("trigger_1", "Incoming Task Payload", WorkflowNodeType.Trigger, null, null, 60, 200),
            new("agent_planner", plannerAgent.Name, WorkflowNodeType.Agent, plannerAgent.Id,
                "Analyze input objective and produce an execution blueprint.", 360, 200),
            new("agent_researcher", researcherAgent.Name, WorkflowNodeType.Agent, researcherAgent.Id,
                "Execute technical research and synthesize findings based on blueprint.", 680, 110),
            new("agent_reviewer", reviewerAgent.Name, WorkflowNodeType.Agent, reviewerAgent.Id,
                "Audit research output for accuracy, security, and completeness.", 680, 300),
            new("output_1", "Final Synthesized Report", WorkflowNodeType.Output, null, null, 1020, 200)
        };

        var edges = new List<WorkflowEdge>
        {
            new("e_trigger_planner", "trigger_1", "agent_planner", null, "User Prompt"),
            new("e_planner_researcher", "agent_planner", "agent_researcher", null, "Subtasks"),
            new("e_researcher_reviewer", "agent_researcher", "agent_reviewer", null, "Draft Artifact"),
            new("e_reviewer_output", "agent_reviewer", "output_1", null, "Approved Report")
        };

        var starterWorkflow = Workflow.Create(
            name: "Multi-Agent Research & QA Pipeline",
            description: "End-to-end autonomous pipeline: Task Planning -> Deep Research -> Security & Quality Review.",
            nodes: nodes,
            edges: edges).Value;

        Workflows[starterWorkflow.Id] = starterWorkflow;
    }
}

public sealed class InMemoryAgentConfigRepository(InMemoryDataStore store) : IAgentConfigRepository
{
    public Task<IReadOnlyList<AgentConnectionConfig>> ListAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentConnectionConfig> list = store.AgentConfigs.Values
            .OrderByDescending(c => c.CreatedAtUtc)
            .ToList();
        return Task.FromResult(list);
    }

    public Task<AgentConnectionConfig?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        store.AgentConfigs.TryGetValue(id, out var config);
        return Task.FromResult(config);
    }

    public Task<AgentConnectionConfig?> GetActiveAsync(CancellationToken cancellationToken = default)
    {
        var active = store.AgentConfigs.Values
            .OrderByDescending(c => c.UpdatedAtUtc ?? c.CreatedAtUtc)
            .FirstOrDefault(c => c.IsActive);
        return Task.FromResult(active);
    }

    public Task<AgentConnectionConfig?> GetActiveAsync(AiAgentProviderType providerType, CancellationToken cancellationToken = default)
    {
        var active = store.AgentConfigs.Values
            .Where(c => c.IsActive && c.ProviderType == providerType)
            .OrderByDescending(c => c.UpdatedAtUtc ?? c.CreatedAtUtc)
            .FirstOrDefault();
        return Task.FromResult(active);
    }

    public Task AddAsync(AgentConnectionConfig config, CancellationToken cancellationToken = default)
    {
        store.AgentConfigs[config.Id] = config;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(AgentConnectionConfig config, CancellationToken cancellationToken = default)
    {
        store.AgentConfigs[config.Id] = config;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(AgentConnectionConfig config, CancellationToken cancellationToken = default)
    {
        store.AgentConfigs.TryRemove(config.Id, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryAgentRepository(InMemoryDataStore store) : IAgentRepository
{
    public Task<IReadOnlyList<Agent>> ListAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Agent> list = store.Agents.Values
            .OrderByDescending(a => a.CreatedAtUtc)
            .ToList();
        return Task.FromResult(list);
    }

    public Task<Agent?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        store.Agents.TryGetValue(id, out var agent);
        return Task.FromResult(agent);
    }

    public Task<bool> ExistsByNameAsync(string name, Guid? excludeId = null, CancellationToken cancellationToken = default)
    {
        var exists = store.Agents.Values.Any(a =>
            (!excludeId.HasValue || a.Id != excludeId.Value) &&
            string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(exists);
    }

    public Task AddAsync(Agent agent, CancellationToken cancellationToken = default)
    {
        store.Agents[agent.Id] = agent;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(Agent agent, CancellationToken cancellationToken = default)
    {
        store.Agents[agent.Id] = agent;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Agent agent, CancellationToken cancellationToken = default)
    {
        store.Agents.TryRemove(agent.Id, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryWorkflowRepository(InMemoryDataStore store) : IWorkflowRepository
{
    public Task<IReadOnlyList<Workflow>> ListAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<Workflow> list = store.Workflows.Values
            .OrderByDescending(w => w.UpdatedAtUtc ?? w.CreatedAtUtc)
            .ToList();
        return Task.FromResult(list);
    }

    public Task<Workflow?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        store.Workflows.TryGetValue(id, out var workflow);
        return Task.FromResult(workflow);
    }

    public Task AddAsync(Workflow workflow, CancellationToken cancellationToken = default)
    {
        store.Workflows[workflow.Id] = workflow;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(Workflow workflow, CancellationToken cancellationToken = default)
    {
        store.Workflows[workflow.Id] = workflow;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Workflow workflow, CancellationToken cancellationToken = default)
    {
        store.Workflows.TryRemove(workflow.Id, out _);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryWorkflowRunRepository(InMemoryDataStore store) : IWorkflowRunRepository
{
    public Task<IReadOnlyList<WorkflowRun>> ListAsync(Guid? workflowId = null, CancellationToken cancellationToken = default)
    {
        var query = store.Runs.Values.AsEnumerable();
        if (workflowId.HasValue)
        {
            query = query.Where(r => r.WorkflowId == workflowId.Value);
        }

        IReadOnlyList<WorkflowRun> list = query
            .OrderByDescending(r => r.CreatedAtUtc)
            .ToList();
        return Task.FromResult(list);
    }

    public Task<WorkflowRun?> GetByIdAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        store.Runs.TryGetValue(runId, out var run);
        return Task.FromResult(run);
    }

    public Task AddAsync(WorkflowRun run, CancellationToken cancellationToken = default)
    {
        store.Runs[run.Id] = run;
        return Task.CompletedTask;
    }

    public Task UpdateAsync(WorkflowRun run, CancellationToken cancellationToken = default)
    {
        store.Runs[run.Id] = run;
        return Task.CompletedTask;
    }
}
