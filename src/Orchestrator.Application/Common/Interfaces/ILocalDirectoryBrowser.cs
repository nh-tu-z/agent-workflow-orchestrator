using Orchestrator.Domain.Common;

namespace Orchestrator.Application.Common.Interfaces;

public sealed record LocalDirectoryEntryDto(
    string Name,
    string FullPath,
    bool HasSubdirectories);

public sealed record LocalDirectoryBrowseResultDto(
    string CurrentPath,
    string? ParentPath,
    string FolderName,
    IReadOnlyList<LocalDirectoryEntryDto> Directories);

public interface ILocalDirectoryBrowser
{
    Result<LocalDirectoryBrowseResultDto> Browse(string? path = null);
}

