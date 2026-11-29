using FluentValidation;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.Workspaces;

namespace Orchestrator.Application.Features.Workspaces;

public sealed record WorkspaceResponse(
    Guid Id,
    string Name,
    string FolderPath,
    string? Description,
    bool FolderExists,
    int SessionCount,
    DateTimeOffset? LastSessionAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static WorkspaceResponse FromDomain(
        Workspace workspace,
        bool folderExists,
        int sessionCount,
        DateTimeOffset? lastSessionAtUtc) =>
        new(
            workspace.Id,
            workspace.Name,
            workspace.FolderPath,
            workspace.Description,
            folderExists,
            sessionCount,
            lastSessionAtUtc,
            workspace.CreatedAtUtc,
            workspace.UpdatedAtUtc);
}

// 1. List Workspaces Slice
public sealed record ListWorkspacesQuery : IQuery<IReadOnlyList<WorkspaceResponse>>;

public sealed class ListWorkspacesHandler(
    IWorkspaceRepository repository,
    IWorkspaceSessionScanner sessionScanner)
    : IQueryHandler<ListWorkspacesQuery, IReadOnlyList<WorkspaceResponse>>
{
    public async Task<Result<IReadOnlyList<WorkspaceResponse>>> HandleAsync(
        ListWorkspacesQuery query,
        CancellationToken cancellationToken = default)
    {
        var workspaces = await repository.ListAsync(cancellationToken);
        var responses = new List<WorkspaceResponse>(workspaces.Count);

        foreach (var workspace in workspaces)
        {
            var folderExists = sessionScanner.DirectoryExists(workspace.FolderPath);
            var sessions = sessionScanner.ScanSessionsForWorkspace(workspace.FolderPath, forceRefresh: false);
            var lastSessionAt = sessions.FirstOrDefault()?.UpdatedAtUtc ?? sessions.FirstOrDefault()?.StartedAtUtc;

            responses.Add(WorkspaceResponse.FromDomain(
                workspace,
                folderExists,
                sessions.Count,
                lastSessionAt));
        }

        IReadOnlyList<WorkspaceResponse> ordered = responses
            .OrderByDescending(w => w.LastSessionAtUtc ?? w.CreatedAtUtc)
            .ToList();

        return Result.Success(ordered);
    }
}

// 2. Get Workspace By ID Slice
public sealed record GetWorkspaceByIdQuery(Guid Id) : IQuery<WorkspaceResponse>;

public sealed class GetWorkspaceByIdHandler(
    IWorkspaceRepository repository,
    IWorkspaceSessionScanner sessionScanner)
    : IQueryHandler<GetWorkspaceByIdQuery, WorkspaceResponse>
{
    public async Task<Result<WorkspaceResponse>> HandleAsync(
        GetWorkspaceByIdQuery query,
        CancellationToken cancellationToken = default)
    {
        var workspace = await repository.GetByIdAsync(query.Id, cancellationToken);
        if (workspace is null)
        {
            return Result.Failure<WorkspaceResponse>(WorkspaceErrors.NotFound(query.Id));
        }

        var folderExists = sessionScanner.DirectoryExists(workspace.FolderPath);
        var sessions = sessionScanner.ScanSessionsForWorkspace(workspace.FolderPath, forceRefresh: false);
        var lastSessionAt = sessions.FirstOrDefault()?.UpdatedAtUtc ?? sessions.FirstOrDefault()?.StartedAtUtc;

        return Result.Success(WorkspaceResponse.FromDomain(
            workspace,
            folderExists,
            sessions.Count,
            lastSessionAt));
    }
}

// 3. Create Workspace Slice
public sealed record CreateWorkspaceCommand(
    string FolderPath,
    string? Name = null,
    string? Description = null) : ICommand<WorkspaceResponse>;

public sealed class CreateWorkspaceValidator : AbstractValidator<CreateWorkspaceCommand>
{
    public CreateWorkspaceValidator()
    {
        RuleFor(x => x.FolderPath)
            .NotEmpty().WithMessage("Folder path is required.")
            .MaximumLength(1024);

        RuleFor(x => x.Name)
            .MaximumLength(120)
            .When(x => !string.IsNullOrWhiteSpace(x.Name));

        RuleFor(x => x.Description)
            .MaximumLength(500)
            .When(x => !string.IsNullOrWhiteSpace(x.Description));
    }
}

public sealed class CreateWorkspaceHandler(
    IWorkspaceRepository repository,
    IWorkspaceSessionScanner sessionScanner,
    IValidator<CreateWorkspaceCommand> validator)
    : ICommandHandler<CreateWorkspaceCommand, WorkspaceResponse>
{
    public async Task<Result<WorkspaceResponse>> HandleAsync(
        CreateWorkspaceCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return Result.Failure<WorkspaceResponse>(
                Error.Validation("Workspaces.Validation", string.Join("; ", validation.Errors.Select(e => e.ErrorMessage))));
        }

        var canonicalPath = sessionScanner.ResolveCanonicalPath(command.FolderPath);
        if (string.IsNullOrWhiteSpace(canonicalPath))
        {
            return Result.Failure<WorkspaceResponse>(WorkspaceErrors.FolderPathRequired);
        }

        if (!sessionScanner.DirectoryExists(canonicalPath))
        {
            return Result.Failure<WorkspaceResponse>(WorkspaceErrors.DirectoryNotFound(canonicalPath));
        }

        var normalizedPath = Workspace.NormalizeFolderPath(canonicalPath);
        if (await repository.ExistsByFolderPathAsync(normalizedPath, null, cancellationToken))
        {
            return Result.Failure<WorkspaceResponse>(WorkspaceErrors.DuplicateFolderPath);
        }

        var createResult = Workspace.Create(normalizedPath, command.Name, command.Description);
        if (createResult.IsFailure)
        {
            return Result.Failure<WorkspaceResponse>(createResult.Error);
        }

        var workspace = createResult.Value;
        await repository.AddAsync(workspace, cancellationToken);

        var sessions = sessionScanner.ScanSessionsForWorkspace(workspace.FolderPath, forceRefresh: false);
        var lastSessionAt = sessions.FirstOrDefault()?.UpdatedAtUtc ?? sessions.FirstOrDefault()?.StartedAtUtc;

        return Result.Success(WorkspaceResponse.FromDomain(
            workspace,
            folderExists: true,
            sessionCount: sessions.Count,
            lastSessionAtUtc: lastSessionAt));
    }
}

// 4. Update Workspace Slice
public sealed record UpdateWorkspaceCommand(
    Guid Id,
    string Name,
    string? Description = null) : ICommand<WorkspaceResponse>;

public sealed class UpdateWorkspaceValidator : AbstractValidator<UpdateWorkspaceCommand>
{
    public UpdateWorkspaceValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("Workspace display name is required.")
            .MaximumLength(120);

        RuleFor(x => x.Description)
            .MaximumLength(500)
            .When(x => !string.IsNullOrWhiteSpace(x.Description));
    }
}

public sealed class UpdateWorkspaceHandler(
    IWorkspaceRepository repository,
    IWorkspaceSessionScanner sessionScanner,
    IValidator<UpdateWorkspaceCommand> validator)
    : ICommandHandler<UpdateWorkspaceCommand, WorkspaceResponse>
{
    public async Task<Result<WorkspaceResponse>> HandleAsync(
        UpdateWorkspaceCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            return Result.Failure<WorkspaceResponse>(
                Error.Validation("Workspaces.Validation", string.Join("; ", validation.Errors.Select(e => e.ErrorMessage))));
        }

        var workspace = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (workspace is null)
        {
            return Result.Failure<WorkspaceResponse>(WorkspaceErrors.NotFound(command.Id));
        }

        var renameResult = workspace.Rename(command.Name, command.Description);
        if (renameResult.IsFailure)
        {
            return Result.Failure<WorkspaceResponse>(renameResult.Error);
        }

        await repository.UpdateAsync(workspace, cancellationToken);

        var folderExists = sessionScanner.DirectoryExists(workspace.FolderPath);
        var sessions = sessionScanner.ScanSessionsForWorkspace(workspace.FolderPath, forceRefresh: false);
        var lastSessionAt = sessions.FirstOrDefault()?.UpdatedAtUtc ?? sessions.FirstOrDefault()?.StartedAtUtc;

        return Result.Success(WorkspaceResponse.FromDomain(
            workspace,
            folderExists,
            sessions.Count,
            lastSessionAt));
    }
}

// 5. Delete Workspace Slice
public sealed record DeleteWorkspaceCommand(Guid Id) : ICommand;

public sealed class DeleteWorkspaceHandler(IWorkspaceRepository repository)
    : ICommandHandler<DeleteWorkspaceCommand>
{
    public async Task<Result> HandleAsync(
        DeleteWorkspaceCommand command,
        CancellationToken cancellationToken = default)
    {
        var workspace = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (workspace is null)
        {
            return Result.Failure(WorkspaceErrors.NotFound(command.Id));
        }

        await repository.DeleteAsync(workspace, cancellationToken);
        return Result.Success();
    }
}

// 6. List Workspace Sessions Slice
public sealed record ListWorkspaceSessionsQuery(
    Guid WorkspaceId,
    bool ForceRefresh = false,
    string? Search = null) : IQuery<WorkspaceSessionsSummaryDto>;

public sealed class ListWorkspaceSessionsHandler(
    IWorkspaceRepository repository,
    IWorkspaceSessionScanner sessionScanner)
    : IQueryHandler<ListWorkspaceSessionsQuery, WorkspaceSessionsSummaryDto>
{
    public async Task<Result<WorkspaceSessionsSummaryDto>> HandleAsync(
        ListWorkspaceSessionsQuery query,
        CancellationToken cancellationToken = default)
    {
        var workspace = await repository.GetByIdAsync(query.WorkspaceId, cancellationToken);
        if (workspace is null)
        {
            return Result.Failure<WorkspaceSessionsSummaryDto>(WorkspaceErrors.NotFound(query.WorkspaceId));
        }

        var folderExists = sessionScanner.DirectoryExists(workspace.FolderPath);
        var allSessions = sessionScanner.ScanSessionsForWorkspace(workspace.FolderPath, query.ForceRefresh);

        var filtered = allSessions;
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var needle = query.Search.Trim();
            filtered = allSessions
                .Where(s =>
                    s.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    s.SessionId.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    s.Model.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                    s.SourceBrain.Contains(needle, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var scannedAt = DateTimeOffset.UtcNow;
        workspace.MarkScanned(scannedAt);

        var totalTokens = filtered.Sum(s => s.TotalTokens);

        return Result.Success(new WorkspaceSessionsSummaryDto(
            WorkspaceId: workspace.Id,
            WorkspaceName: workspace.Name,
            FolderPath: workspace.FolderPath,
            FolderExists: folderExists,
            ScannedAtUtc: scannedAt,
            TotalSessionsCount: filtered.Count,
            TotalTokens: totalTokens,
            Sessions: filtered));
    }
}

// 7. Browse Local Directories Slice (for Frontend Folder Picker Modal)
public sealed record BrowseLocalDirectoriesQuery(string? Path = null)
    : IQuery<LocalDirectoryBrowseResultDto>;

public sealed class BrowseLocalDirectoriesHandler(ILocalDirectoryBrowser browser)
    : IQueryHandler<BrowseLocalDirectoriesQuery, LocalDirectoryBrowseResultDto>
{
    public Task<Result<LocalDirectoryBrowseResultDto>> HandleAsync(
        BrowseLocalDirectoriesQuery query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(browser.Browse(query.Path));
}

