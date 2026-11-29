using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.AgentConfigs;
using Orchestrator.Application.Features.Agents;
using Orchestrator.Application.Features.Executions;
using Orchestrator.Application.Features.McpServers;
using Orchestrator.Application.Features.Tools;
using Orchestrator.Application.Features.Workflows;
using Orchestrator.Application.Features.Workspaces;

namespace Orchestrator.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly);

        // Agent Connection Config & Usage Limit Slice Handlers
        services.AddScoped<IQueryHandler<GetSupportedAgentProvidersQuery, IReadOnlyList<AgentProviderMetadataDto>>, GetSupportedAgentProvidersHandler>();
        services.AddScoped<IQueryHandler<ListAgentConfigsQuery, IReadOnlyList<AgentConfigResponse>>, ListAgentConfigsHandler>();
        services.AddScoped<IQueryHandler<GetActiveAgentConfigQuery, AgentConfigResponse?>, GetActiveAgentConfigHandler>();
        services.AddScoped<IQueryHandler<GetAgentConfigByIdQuery, AgentConfigResponse>, GetAgentConfigByIdHandler>();
        services.AddScoped<ICommandHandler<CreateAgentConfigCommand, AgentConfigResponse>, CreateAgentConfigHandler>();
        services.AddScoped<ICommandHandler<UpdateAgentConfigCommand, AgentConfigResponse>, UpdateAgentConfigHandler>();
        services.AddScoped<ICommandHandler<DeleteAgentConfigCommand>, DeleteAgentConfigHandler>();
        services.AddScoped<ICommandHandler<TestSavedAgentConnectionCommand, AgentConnectionTestResultDto>, TestSavedAgentConnectionHandler>();
        services.AddScoped<ICommandHandler<TestPreviewAgentConnectionCommand, AgentConnectionTestResultDto>, TestPreviewAgentConnectionHandler>();
        services.AddScoped<IQueryHandler<GetActiveAgentUsageQuery, AgentUsageSummaryDto>, GetActiveAgentUsageHandler>();
        services.AddScoped<IQueryHandler<GetActiveAccountTokenUsageQuery, AgentAccountTokenUsageDto>, GetActiveAccountTokenUsageHandler>();

        // Agent Slice Handlers
        services.AddScoped<IQueryHandler<ListAgentsQuery, IReadOnlyList<AgentResponse>>, ListAgentsHandler>();
        services.AddScoped<IQueryHandler<GetAgentByIdQuery, AgentResponse>, GetAgentByIdHandler>();
        services.AddScoped<ICommandHandler<CreateAgentCommand, AgentResponse>, CreateAgentHandler>();
        services.AddScoped<ICommandHandler<UpdateAgentCommand, AgentResponse>, UpdateAgentHandler>();
        services.AddScoped<ICommandHandler<DeleteAgentCommand>, DeleteAgentHandler>();

        // Workflow Slice Handlers
        services.AddScoped<IQueryHandler<ListWorkflowsQuery, IReadOnlyList<WorkflowSummaryResponse>>, ListWorkflowsHandler>();
        services.AddScoped<IQueryHandler<GetWorkflowByIdQuery, WorkflowDetailResponse>, GetWorkflowByIdHandler>();
        services.AddScoped<ICommandHandler<CreateWorkflowCommand, WorkflowDetailResponse>, CreateWorkflowHandler>();
        services.AddScoped<ICommandHandler<UpdateWorkflowGraphCommand, WorkflowDetailResponse>, UpdateWorkflowGraphHandler>();

        // Execution Slice Handlers
        services.AddScoped<ICommandHandler<StartWorkflowRunCommand, StartWorkflowRunAcceptedResponse>, StartWorkflowRunHandler>();
        services.AddScoped<IQueryHandler<GetWorkflowRunByIdQuery, WorkflowRunResponse>, GetWorkflowRunByIdHandler>();
        services.AddScoped<IQueryHandler<ListWorkflowRunsQuery, IReadOnlyList<WorkflowRunResponse>>, ListWorkflowRunsHandler>();
        services.AddScoped<ICommandHandler<ResolveStepApprovalCommand, WorkflowRunResponse>, ResolveStepApprovalHandler>();

        // MCP Server Slice Handlers
        services.AddScoped<IQueryHandler<ListMcpServersQuery, IReadOnlyList<McpServerResponse>>, ListMcpServersHandler>();
        services.AddScoped<IQueryHandler<GetMcpServerByIdQuery, McpServerResponse>, GetMcpServerByIdHandler>();
        services.AddScoped<ICommandHandler<CreateMcpServerCommand, McpServerResponse>, CreateMcpServerHandler>();
        services.AddScoped<ICommandHandler<UpdateMcpServerCommand, McpServerResponse>, UpdateMcpServerHandler>();
        services.AddScoped<ICommandHandler<DeleteMcpServerCommand>, DeleteMcpServerHandler>();
        services.AddScoped<ICommandHandler<TestMcpServerConnectionCommand, McpConnectionTestResult>, TestMcpServerConnectionHandler>();
        services.AddScoped<ICommandHandler<SyncMcpServerToolsCommand, McpToolSyncResultResponse>, SyncMcpServerToolsHandler>();

        // Tool Registry Slice Handlers
        services.AddScoped<IQueryHandler<ListRegisteredToolsQuery, IReadOnlyList<RegisteredToolResponse>>, ListRegisteredToolsHandler>();
        services.AddScoped<ICommandHandler<RegisterCustomToolCommand, RegisteredToolResponse>, RegisterCustomToolHandler>();
        services.AddScoped<ICommandHandler<UpdateToolGovernanceCommand, RegisteredToolResponse>, UpdateToolGovernanceHandler>();
        services.AddScoped<ICommandHandler<DeleteRegisteredToolCommand>, DeleteRegisteredToolHandler>();
        services.AddScoped<ICommandHandler<InvokeToolPreviewCommand, ToolInvocationOutcome>, InvokeToolPreviewHandler>();
        services.AddScoped<IQueryHandler<ReadToolOutputPageQuery, ToolOutputPageResult>, ReadToolOutputPageHandler>();

        // Workspace Slice Handlers
        services.AddScoped<IQueryHandler<ListWorkspacesQuery, IReadOnlyList<WorkspaceResponse>>, ListWorkspacesHandler>();
        services.AddScoped<IQueryHandler<GetWorkspaceByIdQuery, WorkspaceResponse>, GetWorkspaceByIdHandler>();
        services.AddScoped<ICommandHandler<CreateWorkspaceCommand, WorkspaceResponse>, CreateWorkspaceHandler>();
        services.AddScoped<ICommandHandler<UpdateWorkspaceCommand, WorkspaceResponse>, UpdateWorkspaceHandler>();
        services.AddScoped<ICommandHandler<DeleteWorkspaceCommand>, DeleteWorkspaceHandler>();
        services.AddScoped<IQueryHandler<ListWorkspaceSessionsQuery, WorkspaceSessionsSummaryDto>, ListWorkspaceSessionsHandler>();
        services.AddScoped<IQueryHandler<BrowseLocalDirectoriesQuery, LocalDirectoryBrowseResultDto>, BrowseLocalDirectoriesHandler>();

        return services;
    }
}
