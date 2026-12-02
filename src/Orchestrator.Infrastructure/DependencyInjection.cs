using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Infrastructure.AgentProviders;
using Orchestrator.Infrastructure.AgentProviders.Antigravity;
using Orchestrator.Infrastructure.AgentProviders.Claude;
using Orchestrator.Infrastructure.ExecutionEngine;
using Orchestrator.Infrastructure.Identity;
using Orchestrator.Infrastructure.Mcp;
using Orchestrator.Infrastructure.Persistence;
using Orchestrator.Infrastructure.Tools;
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

        // Agent provider usage services (Antigravity Cloud Code OAuth / Agy CLI, Anthropic Claude) resolved by provider type
        services.AddSingleton<IAgyCliRunner, AgyCliRunner>();
        services.AddSingleton<IAgentUsageProviderService, AntigravityCloudCodeUsageService>();
        services.AddSingleton<IAgentUsageProviderService, ClaudeUsageService>();
        services.AddSingleton<IAgentUsageProviderRegistry, AgentUsageProviderRegistry>();

        // Workspace Management (JSON File Persistence, Antigravity Session Scanner & Local Folder Browser)
        services.AddSingleton<IWorkspaceRepository>(_ => new JsonFileWorkspaceRepository());
        services.AddSingleton<IWorkspaceSessionScanner>(_ => new AntigravityWorkspaceSessionScanner());
        services.AddSingleton<ILocalDirectoryBrowser, LocalDirectoryBrowser>();

        // P1: MCP Server Registry, Tool Registry (JSON File Persistence), <25k Token Pagination & HITL Approval Gate
        services.AddSingleton<IMcpServerRepository>(_ => new JsonFileMcpServerRepository());
        services.AddSingleton<IToolRegistryRepository>(_ => new JsonFileToolRegistryRepository());
        services.AddSingleton<ToolOutputPaginationCache>();
        services.AddSingleton<IMcpClientService, McpClientService>();
        services.AddScoped<IToolExecutionService, ToolExecutionService>();
        services.AddSingleton<IWorkflowApprovalGate, InMemoryWorkflowApprovalGate>();

        // Identity Seam (Phase 001 No-Auth)
        services.AddScoped<ICurrentUserContext, AnonymousUserContext>();

        // Producer-Consumer Execution Engine & SSE Event Stream
        services.AddSingleton<IWorkflowExecutionQueue, ChannelWorkflowExecutionQueue>();
        services.AddSingleton<IWorkflowEventStream, InMemoryWorkflowEventStream>();
        services.AddHostedService<WorkflowExecutionWorker>();

        return services;
    }
}
