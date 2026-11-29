using Orchestrator.Api.Extensions;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.McpServers;
using Orchestrator.Application.Features.Tools;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Api.Endpoints;

public sealed class McpServerEndpoints : IEndpoint
{
    public sealed record UpsertMcpServerRequest(
        string Name,
        string Description = "",
        string TransportType = "Stdio",
        bool IsEnabled = true,
        string? Command = null,
        string? Arguments = null,
        IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
        string? EndpointUrl = null,
        IReadOnlyDictionary<string, string>? Headers = null);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/mcp-servers").WithTags("McpServers");

        group.MapGet("/", async (
            IQueryHandler<ListMcpServersQuery, IReadOnlyList<McpServerResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new ListMcpServersQuery(), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListMcpServers");

        group.MapGet("/{id:guid}", async (
            Guid id,
            IQueryHandler<GetMcpServerByIdQuery, McpServerResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetMcpServerByIdQuery(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetMcpServerById");

        group.MapPost("/", async (
            UpsertMcpServerRequest request,
            ICommandHandler<CreateMcpServerCommand, McpServerResponse> handler,
            CancellationToken ct) =>
        {
            var command = new CreateMcpServerCommand(
                request.Name,
                request.Description,
                request.TransportType,
                request.IsEnabled,
                request.Command,
                request.Arguments,
                request.EnvironmentVariables,
                request.EndpointUrl,
                request.Headers);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess
                ? Results.Created($"/api/v1/mcp-servers/{result.Value.Id}", result.Value)
                : result.ToProblemDetails();
        }).WithName("CreateMcpServer");

        group.MapPut("/{id:guid}", async (
            Guid id,
            UpsertMcpServerRequest request,
            ICommandHandler<UpdateMcpServerCommand, McpServerResponse> handler,
            CancellationToken ct) =>
        {
            var command = new UpdateMcpServerCommand(
                id,
                request.Name,
                request.Description,
                request.TransportType,
                request.IsEnabled,
                request.Command,
                request.Arguments,
                request.EnvironmentVariables,
                request.EndpointUrl,
                request.Headers);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("UpdateMcpServer");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ICommandHandler<DeleteMcpServerCommand> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new DeleteMcpServerCommand(id), ct);
            return result.IsSuccess ? Results.NoContent() : result.ToProblemDetails();
        }).WithName("DeleteMcpServer");

        group.MapPost("/{id:guid}/test", async (
            Guid id,
            ICommandHandler<TestMcpServerConnectionCommand, McpConnectionTestResult> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new TestMcpServerConnectionCommand(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("TestMcpServerConnection");

        group.MapPost("/{id:guid}/sync-tools", async (
            Guid id,
            ICommandHandler<SyncMcpServerToolsCommand, McpToolSyncResultResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new SyncMcpServerToolsCommand(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("SyncMcpServerTools");
    }
}

public sealed class ToolRegistryEndpoints : IEndpoint
{
    public sealed record RegisterCustomToolRequest(
        string UniqueName,
        string DisplayName,
        string Description = "",
        string Category = "Data",
        string RiskLevel = "Low",
        bool? RequiresApproval = null,
        int MaxOutputTokens = ToolOutputPolicy.DefaultMaxOutputTokens,
        string? InputJsonSchema = null,
        bool IsEnabled = true);

    public sealed record UpdateToolGovernanceRequest(
        string? DisplayName,
        string? Description,
        string Category,
        string RiskLevel,
        bool? RequiresApproval,
        int MaxOutputTokens = ToolOutputPolicy.DefaultMaxOutputTokens,
        bool IsEnabled = true);

    public sealed record InvokeToolPreviewRequest(
        string ArgumentsJson = "{}");

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/tools").WithTags("Tools");

        group.MapGet("/", async (
            string? category,
            string? riskLevel,
            string? sourceType,
            Guid? mcpServerId,
            string? search,
            IQueryHandler<ListRegisteredToolsQuery, IReadOnlyList<RegisteredToolResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(
                new ListRegisteredToolsQuery(category, riskLevel, sourceType, mcpServerId, search),
                ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListRegisteredTools");

        group.MapPost("/", async (
            RegisterCustomToolRequest request,
            ICommandHandler<RegisterCustomToolCommand, RegisteredToolResponse> handler,
            CancellationToken ct) =>
        {
            var command = new RegisterCustomToolCommand(
                request.UniqueName,
                request.DisplayName,
                request.Description,
                request.Category,
                request.RiskLevel,
                request.RequiresApproval,
                request.MaxOutputTokens,
                request.InputJsonSchema,
                request.IsEnabled);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess
                ? Results.Created($"/api/v1/tools/{result.Value.Id}", result.Value)
                : result.ToProblemDetails();
        }).WithName("RegisterCustomTool");

        group.MapPut("/{id:guid}/governance", async (
            Guid id,
            UpdateToolGovernanceRequest request,
            ICommandHandler<UpdateToolGovernanceCommand, RegisteredToolResponse> handler,
            CancellationToken ct) =>
        {
            var command = new UpdateToolGovernanceCommand(
                id,
                request.DisplayName,
                request.Description,
                request.Category,
                request.RiskLevel,
                request.RequiresApproval,
                request.MaxOutputTokens,
                request.IsEnabled);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("UpdateToolGovernance");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ICommandHandler<DeleteRegisteredToolCommand> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new DeleteRegisteredToolCommand(id), ct);
            return result.IsSuccess ? Results.NoContent() : result.ToProblemDetails();
        }).WithName("DeleteRegisteredTool");

        group.MapPost("/{uniqueName}/invoke", async (
            string uniqueName,
            InvokeToolPreviewRequest request,
            ICommandHandler<InvokeToolPreviewCommand, ToolInvocationOutcome> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(
                new InvokeToolPreviewCommand(uniqueName, request.ArgumentsJson),
                ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("InvokeToolPreview");

        group.MapGet("/paged-output/{cursor}", async (
            string cursor,
            int? page,
            IQueryHandler<ReadToolOutputPageQuery, ToolOutputPageResult> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(
                new ReadToolOutputPageQuery(cursor, page ?? 1),
                ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ReadToolOutputPage");
    }
}
