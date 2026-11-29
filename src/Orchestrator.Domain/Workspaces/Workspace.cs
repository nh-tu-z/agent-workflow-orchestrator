using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.Workspaces;

public static class WorkspaceErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("Workspaces.NotFound", $"Workspace with ID '{id}' was not found.");

    public static readonly Error FolderPathRequired =
        Error.Validation("Workspaces.FolderPathRequired", "Workspace folder path is required.");

    public static Error DirectoryNotFound(string folderPath) =>
        Error.Validation("Workspaces.DirectoryNotFound", $"Local directory '{folderPath}' does not exist or is not accessible.");

    public static readonly Error DuplicateFolderPath =
        Error.Conflict("Workspaces.DuplicateFolderPath", "A workspace for this folder path already exists.");

    public static readonly Error NameRequired =
        Error.Validation("Workspaces.NameRequired", "Workspace display name is required.");

    public static readonly Error NameTooLong =
        Error.Validation("Workspaces.NameTooLong", "Workspace display name must be 120 characters or fewer.");
}

public sealed class Workspace : AggregateRoot<Guid>
{
    private Workspace()
    {
    }

    private Workspace(
        Guid id,
        string name,
        string folderPath,
        string? description,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? updatedAtUtc,
        DateTimeOffset? lastScannedAtUtc) : base(id)
    {
        Name = name;
        FolderPath = folderPath;
        Description = description;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = updatedAtUtc;
        LastScannedAtUtc = lastScannedAtUtc;
    }

    public string Name { get; private set; } = string.Empty;
    public string FolderPath { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public DateTimeOffset? LastScannedAtUtc { get; private set; }

    public static Result<Workspace> Create(
        string folderPath,
        string? name = null,
        string? description = null)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return Result.Failure<Workspace>(WorkspaceErrors.FolderPathRequired);
        }

        var normalizedPath = NormalizeFolderPath(folderPath);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return Result.Failure<Workspace>(WorkspaceErrors.FolderPathRequired);
        }

        var resolvedName = string.IsNullOrWhiteSpace(name)
            ? ExtractFolderName(normalizedPath)
            : name.Trim();

        if (string.IsNullOrWhiteSpace(resolvedName))
        {
            return Result.Failure<Workspace>(WorkspaceErrors.NameRequired);
        }

        if (resolvedName.Length > 120)
        {
            return Result.Failure<Workspace>(WorkspaceErrors.NameTooLong);
        }

        var normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? null
            : description.Trim();

        var workspace = new Workspace(
            Guid.NewGuid(),
            resolvedName,
            normalizedPath,
            normalizedDescription,
            DateTimeOffset.UtcNow,
            null,
            null);

        return Result.Success(workspace);
    }

    public static Workspace Rehydrate(
        Guid id,
        string name,
        string folderPath,
        string? description,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? updatedAtUtc,
        DateTimeOffset? lastScannedAtUtc) =>
        new(id, name, NormalizeFolderPath(folderPath), description, createdAtUtc, updatedAtUtc, lastScannedAtUtc);

    public Result Rename(string name, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure(WorkspaceErrors.NameRequired);
        }

        var trimmed = name.Trim();
        if (trimmed.Length > 120)
        {
            return Result.Failure(WorkspaceErrors.NameTooLong);
        }

        Name = trimmed;
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        Touch();
        return Result.Success();
    }

    public void MarkScanned(DateTimeOffset scannedAtUtc)
    {
        LastScannedAtUtc = scannedAtUtc;
    }

    public static string NormalizeFolderPath(string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        // Preserve Unix root "/" or Windows drive root "C:\"
        if (trimmed == "/" || trimmed == "\\")
        {
            return trimmed;
        }

        var withoutTrailing = trimmed.TrimEnd('/', '\\');
        if (withoutTrailing.Length == 2 && withoutTrailing[1] == ':')
        {
            return withoutTrailing + "\\";
        }

        return string.IsNullOrEmpty(withoutTrailing) ? trimmed : withoutTrailing;
    }

    public static string ExtractFolderName(string folderPath)
    {
        var normalized = NormalizeFolderPath(folderPath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        if (normalized == "/" || normalized == "\\")
        {
            return normalized;
        }

        var trimmed = normalized.TrimEnd('/', '\\');
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        if (lastSep >= 0 && lastSep < trimmed.Length - 1)
        {
            return trimmed[(lastSep + 1)..];
        }

        return trimmed;
    }
}

