using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.Workspaces;

namespace Orchestrator.Infrastructure.Workspaces;

public sealed class LocalDirectoryBrowser : ILocalDirectoryBrowser
{
    public Result<LocalDirectoryBrowseResultDto> Browse(string? path = null)
    {
        string targetPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            targetPath = !string.IsNullOrWhiteSpace(home) && Directory.Exists(home)
                ? home
                : Directory.GetCurrentDirectory();
        }
        else
        {
            var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
            if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded == "~")
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    expanded = expanded == "~"
                        ? home
                        : Path.Combine(home, expanded[2..]);
                }
            }

            try
            {
                targetPath = Path.GetFullPath(expanded);
            }
            catch (Exception ex)
            {
                return Result.Failure<LocalDirectoryBrowseResultDto>(
                    Error.Validation("Workspaces.InvalidPath", $"Invalid directory path: {ex.Message}"));
            }
        }

        if (!Directory.Exists(targetPath))
        {
            return Result.Failure<LocalDirectoryBrowseResultDto>(WorkspaceErrors.DirectoryNotFound(targetPath));
        }

        var normalizedCurrent = Workspace.NormalizeFolderPath(targetPath);
        var parentPath = Directory.GetParent(normalizedCurrent)?.FullName;
        var entries = new List<LocalDirectoryEntryDto>();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(normalizedCurrent))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.'))
                {
                    continue;
                }

                var hasSubdirs = false;
                try
                {
                    hasSubdirs = Directory.EnumerateDirectories(dir).Any();
                }
                catch
                {
                    // Ignore inaccessible subdirectories
                }

                entries.Add(new LocalDirectoryEntryDto(
                    Name: name,
                    FullPath: Workspace.NormalizeFolderPath(dir),
                    HasSubdirectories: hasSubdirs));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Result.Failure<LocalDirectoryBrowseResultDto>(
                Error.Validation("Workspaces.AccessDenied", $"Permission denied when reading directory '{normalizedCurrent}'."));
        }
        catch (IOException ex)
        {
            return Result.Failure<LocalDirectoryBrowseResultDto>(
                Error.Failure("Workspaces.BrowseFailed", $"Unable to browse directory '{normalizedCurrent}': {ex.Message}"));
        }

        var sorted = entries
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Result.Success(new LocalDirectoryBrowseResultDto(
            CurrentPath: normalizedCurrent,
            ParentPath: parentPath is not null ? Workspace.NormalizeFolderPath(parentPath) : null,
            FolderName: Workspace.ExtractFolderName(normalizedCurrent),
            Directories: sorted));
    }
}

