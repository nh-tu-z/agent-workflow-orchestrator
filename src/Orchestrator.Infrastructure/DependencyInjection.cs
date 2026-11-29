using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Infrastructure.AgentProviders.Antigravity;
using Orchestrator.Infrastructure.ExecutionEngine;
using Orchestrator.Infrastructure.Identity;
using Orchestrator.Infrastructure.Persistence;
using Orchestrator.Infrastructure.Workspaces;

namespace Orchestrator.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services)
    {
        // Singleton seeded data store & repositories
        services.AddSingleton<InMemoryDataStore>();
        services.AddScoped<IAgentConfigRepository, InMemoryAgentConfigRepository>();
        services.AddScoped<IAgentRepository, InMemoryAgentRepository>();
        services.AddScoped<IWorkflowRepository, InMemoryWorkflowRepository>();
        services.AddScoped<IWorkflowRunRepository, InMemoryWorkflowRunRepository>();

        // Antigravity Cloud Code OAuth & Usage Limit Provider Service
        services.AddSingleton<IAgentUsageProviderService, AntigravityCloudCodeUsageService>();

        // Workspace Management (JSON File Persistence, Antigravity Session Scanner & Local Folder Browser)
        services.AddSingleton<IWorkspaceRepository>(_ => new JsonFileWorkspaceRepository());
        services.AddSingleton<IWorkspaceSessionScanner>(_ => new AntigravityWorkspaceSessionScanner());
        services.AddSingleton<ILocalDirectoryBrowser, LocalDirectoryBrowser>();

        // Identity Seam (Phase 001 No-Auth)
        services.AddScoped<ICurrentUserContext, AnonymousUserContext>();

        // Producer-Consumer Execution Engine & SSE Event Stream
        services.AddSingleton<IWorkflowExecutionQueue, ChannelWorkflowExecutionQueue>();
        services.AddSingleton<IWorkflowEventStream, InMemoryWorkflowEventStream>();
        services.AddHostedService<WorkflowExecutionWorker>();

        return services;
    }
}
