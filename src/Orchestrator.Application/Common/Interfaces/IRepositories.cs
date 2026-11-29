using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Agents;
using Orchestrator.Domain.Executions;
using Orchestrator.Domain.McpServers;
using Orchestrator.Domain.Tools;
using Orchestrator.Domain.Workflows;
using Orchestrator.Domain.Workspaces;

namespace Orchestrator.Application.Common.Interfaces;

public interface IAgentConfigRepository
{
    Task<IReadOnlyList<AgentConnectionConfig>> ListAsync(CancellationToken cancellationToken = default);
    Task<AgentConnectionConfig?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<AgentConnectionConfig?> GetActiveAsync(CancellationToken cancellationToken = default);
    Task<AgentConnectionConfig?> GetActiveAsync(AiAgentProviderType providerType, CancellationToken cancellationToken = default);
    Task AddAsync(AgentConnectionConfig config, CancellationToken cancellationToken = default);
    Task UpdateAsync(AgentConnectionConfig config, CancellationToken cancellationToken = default);
    Task DeleteAsync(AgentConnectionConfig config, CancellationToken cancellationToken = default);
}

public interface IAgentRepository
{
    Task<IReadOnlyList<Agent>> ListAsync(CancellationToken cancellationToken = default);
    Task<Agent?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<bool> ExistsByNameAsync(string name, Guid? excludeId = null, CancellationToken cancellationToken = default);
    Task AddAsync(Agent agent, CancellationToken cancellationToken = default);
    Task UpdateAsync(Agent agent, CancellationToken cancellationToken = default);
    Task DeleteAsync(Agent agent, CancellationToken cancellationToken = default);
}

public interface IWorkflowRepository
{
    Task<IReadOnlyList<Workflow>> ListAsync(CancellationToken cancellationToken = default);
    Task<Workflow?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task AddAsync(Workflow workflow, CancellationToken cancellationToken = default);
    Task UpdateAsync(Workflow workflow, CancellationToken cancellationToken = default);
    Task DeleteAsync(Workflow workflow, CancellationToken cancellationToken = default);
}

public interface IWorkflowRunRepository
{
    Task<IReadOnlyList<WorkflowRun>> ListAsync(Guid? workflowId = null, CancellationToken cancellationToken = default);
    Task<WorkflowRun?> GetByIdAsync(Guid runId, CancellationToken cancellationToken = default);
    Task AddAsync(WorkflowRun run, CancellationToken cancellationToken = default);
    Task UpdateAsync(WorkflowRun run, CancellationToken cancellationToken = default);
}

public interface IWorkspaceRepository
{
    Task<IReadOnlyList<Workspace>> ListAsync(CancellationToken cancellationToken = default);
    Task<Workspace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<bool> ExistsByFolderPathAsync(string normalizedFolderPath, Guid? excludeId = null, CancellationToken cancellationToken = default);
    Task AddAsync(Workspace workspace, CancellationToken cancellationToken = default);
    Task UpdateAsync(Workspace workspace, CancellationToken cancellationToken = default);
    Task DeleteAsync(Workspace workspace, CancellationToken cancellationToken = default);
}

public interface IMcpServerRepository
{
    Task<IReadOnlyList<McpServer>> ListAsync(CancellationToken cancellationToken = default);
    Task<McpServer?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<bool> ExistsByNameAsync(string name, Guid? excludeId = null, CancellationToken cancellationToken = default);
    Task AddAsync(McpServer server, CancellationToken cancellationToken = default);
    Task UpdateAsync(McpServer server, CancellationToken cancellationToken = default);
    Task DeleteAsync(McpServer server, CancellationToken cancellationToken = default);
}

public interface IToolRegistryRepository
{
    Task<IReadOnlyList<RegisteredTool>> ListAsync(CancellationToken cancellationToken = default);
    Task<RegisteredTool?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<RegisteredTool?> GetByUniqueNameAsync(string uniqueName, CancellationToken cancellationToken = default);
    Task<bool> ExistsByUniqueNameAsync(string uniqueName, Guid? excludeId = null, CancellationToken cancellationToken = default);
    Task AddAsync(RegisteredTool tool, CancellationToken cancellationToken = default);
    Task UpdateAsync(RegisteredTool tool, CancellationToken cancellationToken = default);
    Task UpsertBatchAsync(IEnumerable<RegisteredTool> tools, CancellationToken cancellationToken = default);
    Task DeleteAsync(RegisteredTool tool, CancellationToken cancellationToken = default);
    Task DeleteByMcpServerIdAsync(Guid mcpServerId, CancellationToken cancellationToken = default);
    Task DeleteByTargetAgentIdAsync(Guid targetAgentId, CancellationToken cancellationToken = default);
}
