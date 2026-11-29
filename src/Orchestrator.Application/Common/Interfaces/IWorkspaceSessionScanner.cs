namespace Orchestrator.Application.Common.Interfaces;

public sealed record WorkspaceSessionDto(
    string SessionId,
    string Title,
    string SourceBrain,
    string Model,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    int UserTurnsCount,
    int LlmStepsCount,
    long InputTokens,
    long CacheReadTokens,
    long TotalPromptTokens,
    long OutputTokens,
    long TotalTokens,
    double CacheHitRatePercentage,
    long CurrentContextWindowTokens,
    long PeakContextWindowTokens,
    IReadOnlyList<string> MatchedPaths);

public sealed record WorkspaceSessionsSummaryDto(
    Guid WorkspaceId,
    string WorkspaceName,
    string FolderPath,
    bool FolderExists,
    DateTimeOffset ScannedAtUtc,
    int TotalSessionsCount,
    long TotalTokens,
    IReadOnlyList<WorkspaceSessionDto> Sessions);

public interface IWorkspaceSessionScanner
{
    IReadOnlyList<WorkspaceSessionDto> ScanSessionsForWorkspace(
        string folderPath,
        bool forceRefresh = false);

    bool DirectoryExists(string folderPath);
    string ResolveCanonicalPath(string folderPath);
}

