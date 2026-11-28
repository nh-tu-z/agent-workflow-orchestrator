using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.Agents;
using Orchestrator.Application.Features.Executions;
using Orchestrator.Application.Features.Workflows;

namespace Orchestrator.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly);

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

        return services;
    }
}
