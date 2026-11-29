using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.AgentConfigs;
using Orchestrator.Application.Features.Agents;
using Orchestrator.Application.Features.Executions;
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
