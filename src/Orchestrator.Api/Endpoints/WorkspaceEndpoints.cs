using Orchestrator.Api.Extensions;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.Workspaces;

namespace Orchestrator.Api.Endpoints;

public sealed class WorkspaceEndpoints : IEndpoint
{
    public sealed record CreateWorkspaceRequest(
        string FolderPath,
        string? Name = null,
        string? Description = null);

    public sealed record UpdateWorkspaceRequest(
        string Name,
        string? Description = null);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/workspaces").WithTags("Workspaces");

        group.MapGet("/browse", async (
            string? path,
            IQueryHandler<BrowseLocalDirectoriesQuery, LocalDirectoryBrowseResultDto> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new BrowseLocalDirectoriesQuery(path), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("BrowseLocalDirectories");

        group.MapGet("/", async (
            IQueryHandler<ListWorkspacesQuery, IReadOnlyList<WorkspaceResponse>> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new ListWorkspacesQuery(), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListWorkspaces");

        group.MapGet("/{id:guid}", async (
            Guid id,
            IQueryHandler<GetWorkspaceByIdQuery, WorkspaceResponse> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new GetWorkspaceByIdQuery(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("GetWorkspaceById");

        group.MapPost("/", async (
            CreateWorkspaceRequest request,
            ICommandHandler<CreateWorkspaceCommand, WorkspaceResponse> handler,
            CancellationToken ct) =>
        {
            var command = new CreateWorkspaceCommand(
                request.FolderPath,
                request.Name,
                request.Description);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess
                ? Results.Created($"/api/v1/workspaces/{result.Value.Id}", result.Value)
                : result.ToProblemDetails();
        }).WithName("CreateWorkspace");

        group.MapPut("/{id:guid}", async (
            Guid id,
            UpdateWorkspaceRequest request,
            ICommandHandler<UpdateWorkspaceCommand, WorkspaceResponse> handler,
            CancellationToken ct) =>
        {
            var command = new UpdateWorkspaceCommand(
                id,
                request.Name,
                request.Description);

            var result = await handler.HandleAsync(command, ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("UpdateWorkspace");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            ICommandHandler<DeleteWorkspaceCommand> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(new DeleteWorkspaceCommand(id), ct);
            return result.IsSuccess ? Results.NoContent() : result.ToProblemDetails();
        }).WithName("DeleteWorkspace");

        group.MapGet("/{id:guid}/sessions", async (
            Guid id,
            bool? forceRefresh,
            string? search,
            IQueryHandler<ListWorkspaceSessionsQuery, WorkspaceSessionsSummaryDto> handler,
            CancellationToken ct) =>
        {
            var result = await handler.HandleAsync(
                new ListWorkspaceSessionsQuery(id, forceRefresh ?? false, search),
                ct);
            return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
        }).WithName("ListWorkspaceSessions");
    }
}

