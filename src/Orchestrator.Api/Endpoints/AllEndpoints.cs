using System.Text.Json;
using Orchestrator.Api.Extensions;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.AgentConfigs;
using Orchestrator.Application.Features.Agents;
using Orchestrator.Application.Features.Executions;
using Orchestrator.Application.Features.Workflows;

namespace Orchestrator.Api.Endpoints;

// 1. System Info Endpoint
public sealed class SystemEndpoints : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        app.MapGet("/system/info", (ICurrentUserContext userContext) =>
            Results.Ok(new
            {
                Service = "Agent Workflow Orchestrator API",
                Version = "1.0.0",
                Architecture = "Pragmatic Clean Architecture + Vertical Slices (REPR)",
                AuthMode = "Phase 001 - Anonymous Seam Active",
                CurrentUser = userContext.UserName,
                SupportedProviders = new[] { "OpenAI", "Anthropic", "Google", "Ollama" },
                SupportedAiAgentAccounts = new[] { "Antigravity" },
                TimestampUtc = DateTimeOffset.UtcNow
            }))
            .WithTags("System")
            .WithName("GetSystemInfo");
    }
}

// 1b. AI Agent Account Connection Config & Usage Limit REPR Endpoints
public sealed class AgentConfigEndpoints : IEndpoint
{
    public sealed record UpsertAgentConfigRequest(
        string DisplayName,
        string ProviderType = "Antigravity",
        string CredentialSource = "AutoLocalDetect",
        string? LocalCredentialPath = null,
        string? AccessToken = null,
        string? RefreshToken = null,
        string? OAuthClientId = null,
        string? OAuthClientSecret = null,
        string? GcpProjectId = null,
        string? UserAgentHeader = null,
        string? ConnectionMode = null,
        string? CliExecutablePath = null,
        string? CliExecutionMode = null,
        string? CliWorkingDirectory = null,
        int? CliTimeoutSeconds = null,
        bool? CliSandboxEnabled = null,
        bool? CliSkipPermissions = null);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/agent-configs").WithTags("AgentConfigs");

        group.MapGet("/providers", async (
            IQueryHandler<GetSupportedAgentProvidersQuery, IReadOnlyList<AgentProviderMetadataDto>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetSupportedAgentProvidersQuery(), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetSupportedAgentProviders");

        group.MapGet("/", async (
            IQueryHandler<ListAgentConfigsQuery, IReadOnlyList<AgentConfigResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new ListAgentConfigsQuery(), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListAgentConfigs");

        group.MapGet("/active", async (
            string? provider,
            IQueryHandler<GetActiveAgentConfigQuery, AgentConfigResponse?> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetActiveAgentConfigQuery(provider), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetActiveAgentConfig");

        group.MapGet("/{id:guid}", async (
            Guid id,
            IQueryHandler<GetAgentConfigByIdQuery, AgentConfigResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetAgentConfigByIdQuery(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetAgentConfigById");

        group.MapPost("/", async (
            UpsertAgentConfigRequest request,
            ICommandHandler<CreateAgentConfigCommand, AgentConfigResponse> handler,
            CancellationToken ct) =>
        {
            var command = new CreateAgentConfigCommand(
                request.DisplayName,
                request.ProviderType,
                request.CredentialSource,
                request.LocalCredentialPath,
                request.AccessToken,
                request.RefreshToken,
                request.OAuthClientId,
                request.OAuthClientSecret,
                request.GcpProjectId,
                request.UserAgentHeader,
                request.ConnectionMode,
                request.CliExecutablePath,
                request.CliExecutionMode,
                request.CliWorkingDirectory,
                request.CliTimeoutSeconds,
                request.CliSandboxEnabled,
                request.CliSkipPermissions);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess
                ? Results.Created($"/api/v1/agent-configs/{result.Value.Id}", result.Value)
                : result.ToProblemDetails();
        }).WithName("CreateAgentConfig");

        group.MapPut("/{id:guid}", async (
            Guid id,
            UpsertAgentConfigRequest request,
            ICommandHandler<UpdateAgentConfigCommand, AgentConfigResponse> handler,
            CancellationToken ct) =>
        {
            var command = new UpdateAgentConfigCommand(
                id,
                request.DisplayName,
                request.ProviderType,
                request.CredentialSource,
                request.LocalCredentialPath,
                request.AccessToken,
                request.RefreshToken,
                request.OAuthClientId,
                request.OAuthClientSecret,
                request.GcpProjectId,
                request.UserAgentHeader,
                request.ConnectionMode,
                request.CliExecutablePath,
                request.CliExecutionMode,
                request.CliWorkingDirectory,
                request.CliTimeoutSeconds,
                request.CliSandboxEnabled,
                request.CliSkipPermissions);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("UpdateAgentConfig");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ICommandHandler<DeleteAgentConfigCommand> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new DeleteAgentConfigCommand(id), ct);
            return result.IsSuccess ? Results.NoContent() : result.ToProblemDetails();
        }).WithName("DeleteAgentConfig");

        group.MapPost("/{id:guid}/test", async (
            Guid id,
            ICommandHandler<TestSavedAgentConnectionCommand, AgentConnectionTestResultDto> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new TestSavedAgentConnectionCommand(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("TestSavedAgentConnection");

        group.MapPost("/test-preview", async (
            UpsertAgentConfigRequest request,
            ICommandHandler<TestPreviewAgentConnectionCommand, AgentConnectionTestResultDto> handler,
            CancellationToken ct) =>
        {
            var command = new TestPreviewAgentConnectionCommand(
                request.DisplayName,
                request.ProviderType,
                request.CredentialSource,
                request.LocalCredentialPath,
                request.AccessToken,
                request.RefreshToken,
                request.OAuthClientId,
                request.OAuthClientSecret,
                request.GcpProjectId,
                request.UserAgentHeader,
                request.ConnectionMode,
                request.CliExecutablePath,
                request.CliExecutionMode,
                request.CliWorkingDirectory,
                request.CliTimeoutSeconds,
                request.CliSandboxEnabled,
                request.CliSkipPermissions);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("TestPreviewAgentConnection");

        group.MapGet("/active/usage", async (
            bool? forceRefresh,
            string? provider,
            IQueryHandler<GetActiveAgentUsageQuery, AgentUsageSummaryDto> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetActiveAgentUsageQuery(forceRefresh ?? false, provider), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetActiveAgentUsage");

        group.MapGet("/active/token-usage", async (
            bool? forceRefresh,
            string? provider,
            IQueryHandler<GetActiveAccountTokenUsageQuery, AgentAccountTokenUsageDto> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetActiveAccountTokenUsageQuery(forceRefresh ?? false, provider), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetActiveAccountTokenUsage");
    }
}

// 2. Agents REPR Endpoints
public sealed class AgentEndpoints : IEndpoint
{
    public sealed record UpsertAgentRequest(
        string Name,
        string Role,
        string Description,
        string ModelProvider,
        string ModelId,
        string SystemPrompt,
        double Temperature = 0.2,
        int MaxTokens = 4096,
        bool IsActive = true,
        IReadOnlyList<string>? Tools = null,
        bool ExposeAsTool = false);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/agents").WithTags("Agents");

        group.MapGet("/", async (
            IQueryHandler<ListAgentsQuery, IReadOnlyList<AgentResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new ListAgentsQuery(), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListAgents");

        group.MapGet("/{id:guid}", async (
            Guid id,
            IQueryHandler<GetAgentByIdQuery, AgentResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetAgentByIdQuery(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetAgentById");

        group.MapPost("/", async (
            UpsertAgentRequest request,
            ICommandHandler<CreateAgentCommand, AgentResponse> handler,
            CancellationToken ct) =>
        {
            var command = new CreateAgentCommand(
                request.Name,
                request.Role,
                request.Description,
                request.ModelProvider,
                request.ModelId,
                request.SystemPrompt,
                request.Temperature,
                request.MaxTokens,
                request.Tools,
                request.ExposeAsTool);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess
                ? Results.Created($"/api/v1/agents/{result.Value.Id}", result.Value)
                : result.ToProblemDetails();
        }).WithName("CreateAgent");

        group.MapPut("/{id:guid}", async (
            Guid id,
            UpsertAgentRequest request,
            ICommandHandler<UpdateAgentCommand, AgentResponse> handler,
            CancellationToken ct) =>
        {
            var command = new UpdateAgentCommand(
                id,
                request.Name,
                request.Role,
                request.Description,
                request.ModelProvider,
                request.ModelId,
                request.SystemPrompt,
                request.Temperature,
                request.MaxTokens,
                request.IsActive,
                request.Tools,
                request.ExposeAsTool);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("UpdateAgent");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ICommandHandler<DeleteAgentCommand> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new DeleteAgentCommand(id), ct);
            return result.IsSuccess ? Results.NoContent() : result.ToProblemDetails();
        }).WithName("DeleteAgent");
    }
}

// 3. Workflows & DAG Graph REPR Endpoints
public sealed class WorkflowEndpoints : IEndpoint
{
    public sealed record CreateWorkflowRequest(
        string Name,
        string Description,
        IReadOnlyList<WorkflowNodeDto>? Nodes = null,
        IReadOnlyList<WorkflowEdgeDto>? Edges = null);

    public sealed record UpdateWorkflowGraphRequest(
        string? Name,
        string? Description,
        string? Status,
        IReadOnlyList<WorkflowNodeDto> Nodes,
        IReadOnlyList<WorkflowEdgeDto> Edges);

    public sealed record TriggerWorkflowRunRequest(string InputPayload = "{}");

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/workflows").WithTags("Workflows");

        group.MapGet("/", async (
            IQueryHandler<ListWorkflowsQuery, IReadOnlyList<WorkflowSummaryResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new ListWorkflowsQuery(), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListWorkflows");

        group.MapGet("/{id:guid}", async (
            Guid id,
            IQueryHandler<GetWorkflowByIdQuery, WorkflowDetailResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetWorkflowByIdQuery(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetWorkflowById");

        group.MapPost("/", async (
            CreateWorkflowRequest request,
            ICommandHandler<CreateWorkflowCommand, WorkflowDetailResponse> handler,
            CancellationToken ct) =>
        {
            var command = new CreateWorkflowCommand(
                request.Name,
                request.Description,
                request.Nodes,
                request.Edges);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess
                ? Results.Created($"/api/v1/workflows/{result.Value.Id}", result.Value)
                : result.ToProblemDetails();
        }).WithName("CreateWorkflow");

        group.MapPut("/{id:guid}/graph", async (
            Guid id,
            UpdateWorkflowGraphRequest request,
            ICommandHandler<UpdateWorkflowGraphCommand, WorkflowDetailResponse> handler,
            CancellationToken ct) =>
        {
            var command = new UpdateWorkflowGraphCommand(
                id,
                request.Name,
                request.Description,
                request.Status,
                request.Nodes,
                request.Edges);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("UpdateWorkflowGraph");

        group.MapPost("/{id:guid}/runs", async (
            Guid id,
            TriggerWorkflowRunRequest request,
            ICommandHandler<StartWorkflowRunCommand, StartWorkflowRunAcceptedResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new StartWorkflowRunCommand(id, request.InputPayload), ct);
            return result.IsSuccess
                ? Results.Accepted($"/api/v1/runs/{result.Value.RunId}", result.Value)
                : result.ToProblemDetails();
        }).WithName("StartWorkflowRun");
    }
}

// 4. Workflow Runs & Server-Sent Events (SSE) Telemetry Endpoints
public sealed class ExecutionEndpoints : IEndpoint
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record ResolveStepApprovalRequest(
        bool Approved,
        string? Comment = null);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/runs").WithTags("Executions");

        group.MapGet("/", async (
            Guid? workflowId,
            IQueryHandler<ListWorkflowRunsQuery, IReadOnlyList<WorkflowRunResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new ListWorkflowRunsQuery(workflowId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListWorkflowRuns");

        group.MapGet("/{runId:guid}", async (
            Guid runId,
            IQueryHandler<GetWorkflowRunByIdQuery, WorkflowRunResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetWorkflowRunByIdQuery(runId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetWorkflowRunById");

        group.MapPost("/{runId:guid}/steps/{nodeId}/approval", async (
            Guid runId,
            string nodeId,
            ResolveStepApprovalRequest request,
            ICommandHandler<ResolveStepApprovalCommand, WorkflowRunResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(
                new ResolveStepApprovalCommand(runId, nodeId, request.Approved, request.Comment),
                ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ResolveStepApproval");

        group.MapGet("/{runId:guid}/stream", async (
            Guid runId,
            IWorkflowEventStream eventStream,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            httpContext.Response.Headers.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers.Connection = "keep-alive";

            await foreach (var streamEvent in eventStream.SubscribeAsync(runId, ct))
            {
                var payload = JsonSerializer.Serialize(streamEvent, SseJsonOptions);
                await httpContext.Response.WriteAsync($"event: {streamEvent.EventType}\n", ct);
                await httpContext.Response.WriteAsync($"data: {payload}\n\n", ct);
                await httpContext.Response.Body.FlushAsync(ct);
            }
        }).WithName("StreamWorkflowRunEvents");
    }
}
