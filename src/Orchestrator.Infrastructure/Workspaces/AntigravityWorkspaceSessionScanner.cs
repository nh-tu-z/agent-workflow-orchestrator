using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.Workspaces;
using Orchestrator.Infrastructure.AgentProviders.Antigravity;

namespace Orchestrator.Infrastructure.Workspaces;

public sealed partial class AntigravityWorkspaceSessionScanner : IWorkspaceSessionScanner
{
    [GeneratedRegex(@"changed setting `Model Selection` from .*? to ([^\.\r\n]+)", RegexOptions.Compiled)]
    private static partial Regex ModelSelectionSettingRegex();

    [GeneratedRegex(@"<USER_REQUEST>\s*([\s\S]*?)\s*</USER_REQUEST>", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex UserRequestTagRegex();

    [GeneratedRegex(@"^\s*-\s+((?:\/|[A-Za-z]:\\)[^\r\n(]+)", RegexOptions.Compiled | RegexOptions.Multiline)]
    private static partial Regex OpenDocumentPathRegex();

    [GeneratedRegex(@"file:///([^\s""'<>)\]]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FileUriRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();

    private static readonly StringComparison PathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private static readonly HashSet<string> PathArgKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Path",
        "Cwd",
        "Directory",
        "TargetFile",
        "SearchPath",
        "ScriptPath",
        "FilePath",
        "FolderPath",
        "AbsolutePath",
        "WorkspacePath"
    };

    private sealed record SummaryDbSessionRecord(
        string ConversationId,
        string Title,
        string Preview,
        int StepCount,
        DateTimeOffset? LastModifiedUtc,
        string SourceLabel,
        IReadOnlyList<string> WorkspacePaths,
        bool IsSubagent);

    private sealed record CachedWorkspaceSessionEntry(
        long FileLength,
        DateTime LastWriteTimeUtc,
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
        long OutputTokens,
        long CurrentContextWindowTokens,
        long PeakContextWindowTokens,
        IReadOnlyList<string> ReferencedPaths);

    private readonly ConcurrentDictionary<string, CachedWorkspaceSessionEntry> _fileCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IReadOnlyList<string>? _customBrainPaths;
    private readonly IReadOnlyList<string>? _customSummaryDbPaths;

    public AntigravityWorkspaceSessionScanner(
        IEnumerable<string>? customBrainPaths = null,
        IEnumerable<string>? customSummaryDbPaths = null)
    {
        var brainList = customBrainPaths?
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        _customBrainPaths = brainList is { Count: > 0 } ? brainList : null;

        var dbList = customSummaryDbPaths?
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        _customSummaryDbPaths = dbList is { Count: > 0 } ? dbList : null;
    }

    public bool DirectoryExists(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        try
        {
            var resolved = ResolveCanonicalPath(folderPath);
            return Directory.Exists(resolved);
        }
        catch
        {
            return false;
        }
    }

    public string ResolveCanonicalPath(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return string.Empty;
        }

        var expanded = Environment.ExpandEnvironmentVariables(folderPath.Trim());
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
            return Workspace.NormalizeFolderPath(Path.GetFullPath(expanded));
        }
        catch
        {
            return Workspace.NormalizeFolderPath(expanded);
        }
    }

    public IReadOnlyList<WorkspaceSessionDto> ScanSessionsForWorkspace(
        string folderPath,
        bool forceRefresh = false)
    {
        if (forceRefresh)
        {
            _fileCache.Clear();
        }

        var normalizedWorkspacePath = ResolveCanonicalPath(folderPath);
        if (string.IsNullOrWhiteSpace(normalizedWorkspacePath))
        {
            return [];
        }

        // 1. Load all transcript entries indexed by conversationId for fast enrichment
        var transcriptsById = LoadTranscriptEntriesByConversationId();

        // 2. Load authoritative workspace ownership from Antigravity conversation_summaries.db
        var summaryRecords = LoadConversationSummariesFromDb();
        var indexedConversationIds = new HashSet<string>(
            summaryRecords.Select(r => r.ConversationId),
            StringComparer.OrdinalIgnoreCase);

        var matchingSessions = new Dictionary<string, WorkspaceSessionDto>(StringComparer.OrdinalIgnoreCase);

        // 2a. Match sessions using authoritative workspace_uris from conversation_summaries.db
        foreach (var summary in summaryRecords)
        {
            if (summary.IsSubagent)
            {
                continue;
            }

            var matchedWorkspaceUris = summary.WorkspacePaths
                .Where(p => IsExactWorkspaceMatch(p, normalizedWorkspacePath))
                .ToList();

            if (matchedWorkspaceUris.Count == 0)
            {
                continue;
            }

            transcriptsById.TryGetValue(summary.ConversationId, out var transcript);
            var dto = BuildSessionDtoFromSummary(summary, transcript, normalizedWorkspacePath);
            matchingSessions[summary.ConversationId] = dto;
        }

        // 2b. Fallback: for brain transcripts NOT present in conversation_summaries.db
        //     (e.g., custom brain dirs in tests or CLI sessions without a summary DB)
        foreach (var (sessionId, entry) in transcriptsById)
        {
            if (indexedConversationIds.Contains(sessionId) || matchingSessions.ContainsKey(sessionId))
            {
                continue;
            }

            var matchedPaths = entry.ReferencedPaths
                .Where(p => IsPathInsideWorkspace(p, normalizedWorkspacePath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();

            if (matchedPaths.Count == 0)
            {
                continue;
            }

            matchingSessions[sessionId] = BuildSessionDtoFromTranscript(entry, matchedPaths);
        }

        return matchingSessions.Values
            .OrderByDescending(s => s.UpdatedAtUtc ?? s.StartedAtUtc ?? DateTimeOffset.MinValue)
            .ToList();
    }

    public static bool IsExactWorkspaceMatch(string candidateWorkspacePath, string normalizedWorkspacePath)
    {
        if (string.IsNullOrWhiteSpace(candidateWorkspacePath) || string.IsNullOrWhiteSpace(normalizedWorkspacePath))
        {
            return false;
        }

        var normalizedCandidate = NormalizeComparablePath(candidateWorkspacePath);
        var normalizedRoot = NormalizeComparablePath(normalizedWorkspacePath);

        return string.Equals(normalizedCandidate, normalizedRoot, PathComparison);
    }

    public static bool IsPathInsideWorkspace(string candidatePath, string normalizedWorkspacePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(normalizedWorkspacePath))
        {
            return false;
        }

        var normalizedCandidate = NormalizeComparablePath(candidatePath);
        var normalizedRoot = NormalizeComparablePath(normalizedWorkspacePath);

        if (string.Equals(normalizedCandidate, normalizedRoot, PathComparison))
        {
            return true;
        }

        if (normalizedRoot == "/" || normalizedRoot.EndsWith(":/", StringComparison.Ordinal))
        {
            return normalizedCandidate.StartsWith(normalizedRoot, PathComparison);
        }

        var prefixWithSeparator = normalizedRoot + "/";
        return normalizedCandidate.StartsWith(prefixWithSeparator, PathComparison);
    }

    public static string? ConvertFileUriToLocalPath(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return null;
        }

        var trimmed = rawUri.Trim();
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                return Workspace.NormalizeFolderPath(uri.LocalPath);
            }

            var stripped = Uri.UnescapeDataString(trimmed["file://".Length..]);
            if (stripped.Length >= 3 && stripped[0] == '/' && char.IsLetter(stripped[1]) && stripped[2] == ':')
            {
                stripped = stripped[1..];
            }

            return Workspace.NormalizeFolderPath(stripped);
        }

        return Workspace.NormalizeFolderPath(trimmed);
    }

    private IReadOnlyList<(string DbPath, string SourceLabel)> GetCandidateSummaryDbPaths()
    {
        if (_customSummaryDbPaths is not null)
        {
            return _customSummaryDbPaths
                .Select(p => (Path.GetFullPath(Environment.ExpandEnvironmentVariables(p.Trim())), "Antigravity"))
                .DistinctBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // If custom brain paths were explicitly injected (e.g. unit tests) without custom summary DBs,
        // do not read the host machine's real conversation_summaries.db.
        if (_customBrainPaths is not null)
        {
            return [];
        }

        var results = new List<(string DbPath, string SourceLabel)>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            results.Add((Path.Combine(userProfile, ".gemini", "antigravity", "conversation_summaries.db"), "Antigravity IDE"));
            results.Add((Path.Combine(userProfile, ".gemini", "antigravity-cli", "conversation_summaries.db"), "Antigravity CLI"));
        }

        return results;
    }

    private IReadOnlyList<SummaryDbSessionRecord> LoadConversationSummariesFromDb()
    {
        var results = new Dictionary<string, SummaryDbSessionRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var (dbPath, sourceLabel) in GetCandidateSummaryDbPaths())
        {
            if (!File.Exists(dbPath))
            {
                continue;
            }

            try
            {
                var connectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Shared
                }.ToString();

                using var connection = new SqliteConnection(connectionString);
                connection.Open();

                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT conversation_id,
                           title,
                           preview,
                           step_count,
                           last_modified_time,
                           workspace_uris,
                           parent_conversation_id,
                           nesting_depth
                    FROM conversation_summaries
                    """;

                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var conversationId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                    if (string.IsNullOrWhiteSpace(conversationId) || results.ContainsKey(conversationId))
                    {
                        continue;
                    }

                    var title = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
                    var preview = reader.IsDBNull(2) ? string.Empty : reader.GetString(2).Trim();
                    var stepCount = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);

                    DateTimeOffset? lastModifiedUtc = null;
                    if (!reader.IsDBNull(4))
                    {
                        var rawTime = reader.GetString(4);
                        if (DateTimeOffset.TryParse(rawTime, out var parsedTime))
                        {
                            lastModifiedUtc = parsedTime.ToUniversalTime();
                        }
                    }

                    var rawWorkspaceUris = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
                    var workspacePaths = ParseWorkspaceUrisJson(rawWorkspaceUris);

                    var parentId = reader.IsDBNull(6) ? string.Empty : reader.GetString(6).Trim();
                    var nestingDepth = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);
                    var isSubagent = !string.IsNullOrWhiteSpace(parentId) || nestingDepth > 0;

                    results[conversationId] = new SummaryDbSessionRecord(
                        ConversationId: conversationId,
                        Title: title,
                        Preview: preview,
                        StepCount: stepCount,
                        LastModifiedUtc: lastModifiedUtc,
                        SourceLabel: sourceLabel,
                        WorkspacePaths: workspacePaths,
                        IsSubagent: isSubagent);
                }
            }
            catch
            {
                // Gracefully skip unreadable SQLite DB and fall back to transcript scanning
            }
        }

        return results.Values.ToList();
    }

    private static IReadOnlyList<string> ParseWorkspaceUrisJson(string rawWorkspaceUris)
    {
        if (string.IsNullOrWhiteSpace(rawWorkspaceUris))
        {
            return [];
        }

        var paths = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(rawWorkspaceUris);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var converted = ConvertFileUriToLocalPath(item.GetString() ?? string.Empty);
                    if (!string.IsNullOrWhiteSpace(converted))
                    {
                        paths.Add(converted);
                    }
                }
            }
        }
        catch
        {
            var converted = ConvertFileUriToLocalPath(rawWorkspaceUris);
            if (!string.IsNullOrWhiteSpace(converted))
            {
                paths.Add(converted);
            }
        }

        return paths;
    }

    private Dictionary<string, CachedWorkspaceSessionEntry> LoadTranscriptEntriesByConversationId()
    {
        var map = new Dictionary<string, CachedWorkspaceSessionEntry>(StringComparer.OrdinalIgnoreCase);
        var candidateBrains = AntigravityLocalTranscriptTokenAggregator.GetCandidateBrainDirectories(_customBrainPaths);

        foreach (var (brainPath, sourceLabel) in candidateBrains)
        {
            if (!Directory.Exists(brainPath))
            {
                continue;
            }

            IEnumerable<string> sessionDirs;
            try
            {
                sessionDirs = Directory.EnumerateDirectories(brainPath);
            }
            catch
            {
                continue;
            }

            foreach (var sessionDir in sessionDirs)
            {
                var sessionId = Path.GetFileName(sessionDir);
                if (string.IsNullOrWhiteSpace(sessionId) || map.ContainsKey(sessionId))
                {
                    continue;
                }

                var transcriptPath = Path.Combine(sessionDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(transcriptPath))
                {
                    continue;
                }

                var entry = TryGetOrParseTranscript(transcriptPath, sessionId, sourceLabel);
                if (entry is not null)
                {
                    map[sessionId] = entry;
                }
            }
        }

        return map;
    }

    private static WorkspaceSessionDto BuildSessionDtoFromSummary(
        SummaryDbSessionRecord summary,
        CachedWorkspaceSessionEntry? transcript,
        string normalizedWorkspacePath)
    {
        var resolvedTitle = !string.IsNullOrWhiteSpace(summary.Title)
            ? summary.Title
            : !string.IsNullOrWhiteSpace(transcript?.Title)
                ? transcript.Title
                : !string.IsNullOrWhiteSpace(summary.Preview)
                    ? TruncateTitle(summary.Preview)
                    : $"Session {summary.ConversationId[..Math.Min(8, summary.ConversationId.Length)]}";

        if (transcript is null)
        {
            return new WorkspaceSessionDto(
                SessionId: summary.ConversationId,
                Title: resolvedTitle,
                SourceBrain: summary.SourceLabel,
                Model: "—",
                StartedAtUtc: summary.LastModifiedUtc,
                UpdatedAtUtc: summary.LastModifiedUtc,
                UserTurnsCount: 0,
                LlmStepsCount: summary.StepCount,
                InputTokens: 0,
                CacheReadTokens: 0,
                TotalPromptTokens: 0,
                OutputTokens: 0,
                TotalTokens: 0,
                CacheHitRatePercentage: 0.0,
                CurrentContextWindowTokens: 0,
                PeakContextWindowTokens: 0,
                MatchedPaths: [normalizedWorkspacePath]);
        }

        var matchedPaths = transcript.ReferencedPaths
            .Where(p => IsPathInsideWorkspace(p, normalizedWorkspacePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        if (matchedPaths.Count == 0)
        {
            matchedPaths.Add(normalizedWorkspacePath);
        }

        var totalPrompt = transcript.InputTokens + transcript.CacheReadTokens;
        var totalTokens = totalPrompt + transcript.OutputTokens;
        var hitRate = totalPrompt > 0
            ? Math.Round((double)transcript.CacheReadTokens / totalPrompt * 100.0, 1)
            : 0.0;

        return new WorkspaceSessionDto(
            SessionId: summary.ConversationId,
            Title: resolvedTitle,
            SourceBrain: transcript.SourceBrain,
            Model: transcript.Model,
            StartedAtUtc: transcript.StartedAtUtc ?? summary.LastModifiedUtc,
            UpdatedAtUtc: transcript.UpdatedAtUtc ?? summary.LastModifiedUtc,
            UserTurnsCount: transcript.UserTurnsCount,
            LlmStepsCount: transcript.LlmStepsCount > 0 ? transcript.LlmStepsCount : summary.StepCount,
            InputTokens: transcript.InputTokens,
            CacheReadTokens: transcript.CacheReadTokens,
            TotalPromptTokens: totalPrompt,
            OutputTokens: transcript.OutputTokens,
            TotalTokens: totalTokens,
            CacheHitRatePercentage: hitRate,
            CurrentContextWindowTokens: transcript.CurrentContextWindowTokens,
            PeakContextWindowTokens: transcript.PeakContextWindowTokens,
            MatchedPaths: matchedPaths);
    }

    private static WorkspaceSessionDto BuildSessionDtoFromTranscript(
        CachedWorkspaceSessionEntry entry,
        IReadOnlyList<string> matchedPaths)
    {
        var totalPrompt = entry.InputTokens + entry.CacheReadTokens;
        var totalTokens = totalPrompt + entry.OutputTokens;
        var hitRate = totalPrompt > 0
            ? Math.Round((double)entry.CacheReadTokens / totalPrompt * 100.0, 1)
            : 0.0;

        return new WorkspaceSessionDto(
            SessionId: entry.SessionId,
            Title: entry.Title,
            SourceBrain: entry.SourceBrain,
            Model: entry.Model,
            StartedAtUtc: entry.StartedAtUtc,
            UpdatedAtUtc: entry.UpdatedAtUtc,
            UserTurnsCount: entry.UserTurnsCount,
            LlmStepsCount: entry.LlmStepsCount,
            InputTokens: entry.InputTokens,
            CacheReadTokens: entry.CacheReadTokens,
            TotalPromptTokens: totalPrompt,
            OutputTokens: entry.OutputTokens,
            TotalTokens: totalTokens,
            CacheHitRatePercentage: hitRate,
            CurrentContextWindowTokens: entry.CurrentContextWindowTokens,
            PeakContextWindowTokens: entry.PeakContextWindowTokens,
            MatchedPaths: matchedPaths);
    }

    private static string NormalizeComparablePath(string path)
    {
        var unified = path.Trim().Replace('\\', '/');
        if (unified == "/")
        {
            return "/";
        }

        var trimmed = unified.TrimEnd('/');
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed + "/";
        }

        return trimmed;
    }

    private CachedWorkspaceSessionEntry? TryGetOrParseTranscript(
        string transcriptPath,
        string sessionId,
        string sourceBrain)
    {
        try
        {
            var fileInfo = new FileInfo(transcriptPath);
            if (!fileInfo.Exists)
            {
                return null;
            }

            var length = fileInfo.Length;
            var lastWriteUtc = fileInfo.LastWriteTimeUtc;

            if (_fileCache.TryGetValue(transcriptPath, out var cached) &&
                cached.FileLength == length &&
                cached.LastWriteTimeUtc == lastWriteUtc)
            {
                return cached;
            }

            var parsed = ParseTranscript(transcriptPath, sessionId, sourceBrain, length, lastWriteUtc);
            if (parsed is not null)
            {
                _fileCache[transcriptPath] = parsed;
            }

            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static CachedWorkspaceSessionEntry? ParseTranscript(
        string transcriptPath,
        string sessionId,
        string sourceBrain,
        long fileLength,
        DateTime lastWriteTimeUtc)
    {
        DateTimeOffset? startedAt = null;
        DateTimeOffset? updatedAt = null;
        string detectedModel = "gemini-default";
        string? detectedTitle = null;
        int userTurns = 0;
        int llmSteps = 0;
        long totalIn = 0;
        long totalCache = 0;
        long totalOut = 0;
        long currentContext = 0;
        long peakContext = 0;

        var referencedPaths = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        using var fileStream = new FileStream(
            transcriptPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fileStream, Encoding.UTF8);

        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '{')
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (root.TryGetProperty("created_at", out var createdProp) &&
                    createdProp.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(createdProp.GetString(), out var stepTime))
                {
                    var utcTime = stepTime.ToUniversalTime();
                    startedAt ??= utcTime;
                    updatedAt = utcTime;
                }

                var stepType = root.TryGetProperty("type", out var typeProp) &&
                               typeProp.ValueKind == JsonValueKind.String
                    ? typeProp.GetString()
                    : null;

                if (string.Equals(stepType, "USER_INPUT", StringComparison.OrdinalIgnoreCase))
                {
                    userTurns++;

                    if (root.TryGetProperty("content", out var contentProp) &&
                        contentProp.ValueKind == JsonValueKind.String)
                    {
                        var contentText = contentProp.GetString();
                        if (!string.IsNullOrWhiteSpace(contentText))
                        {
                            detectedTitle ??= ExtractSessionTitle(contentText);

                            var modelMatch = ModelSelectionSettingRegex().Match(contentText);
                            if (modelMatch.Success && modelMatch.Groups.Count > 1)
                            {
                                detectedModel = modelMatch.Groups[1].Value.Trim();
                            }

                            ExtractPathsFromText(contentText, referencedPaths);
                        }
                    }
                }

                // Extract referenced paths from tool_calls args
                if (root.TryGetProperty("tool_calls", out var toolCallsProp) &&
                    toolCallsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var toolCall in toolCallsProp.EnumerateArray())
                    {
                        if (toolCall.ValueKind != JsonValueKind.Object ||
                            !toolCall.TryGetProperty("args", out var argsProp) ||
                            argsProp.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        foreach (var arg in argsProp.EnumerateObject())
                        {
                            if (!PathArgKeys.Contains(arg.Name) || arg.Value.ValueKind != JsonValueKind.String)
                            {
                                continue;
                            }

                            var cleaned = UnquoteToolArg(arg.Value.GetString());
                            if (LooksLikeAbsolutePath(cleaned))
                            {
                                referencedPaths.Add(cleaned);
                            }
                        }
                    }
                }

                var hasInputTokens = root.TryGetProperty("input_tokens", out var inProp);
                var hasCacheTokens = root.TryGetProperty("cache_read_tokens", out var cacheProp);
                var hasOutputTokens = root.TryGetProperty("output_tokens", out var outProp);

                if (hasInputTokens || hasCacheTokens || hasOutputTokens ||
                    string.Equals(stepType, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase))
                {
                    var stepModel = root.TryGetProperty("model", out var modelProp) &&
                                    modelProp.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(modelProp.GetString())
                        ? modelProp.GetString()!.Trim()
                        : detectedModel;

                    detectedModel = stepModel;

                    long inTok = hasInputTokens && inProp.ValueKind == JsonValueKind.Number && inProp.TryGetInt64(out var iVal)
                        ? iVal
                        : 0;
                    long cacheTok = hasCacheTokens && cacheProp.ValueKind == JsonValueKind.Number && cacheProp.TryGetInt64(out var cVal)
                        ? cVal
                        : 0;
                    long outTok = hasOutputTokens && outProp.ValueKind == JsonValueKind.Number && outProp.TryGetInt64(out var oVal)
                        ? oVal
                        : 0;

                    var promptCtx = inTok + cacheTok;

                    llmSteps++;
                    totalIn += inTok;
                    totalCache += cacheTok;
                    totalOut += outTok;
                    currentContext = promptCtx;
                    if (promptCtx > peakContext)
                    {
                        peakContext = promptCtx;
                    }
                }
            }
            catch
            {
                // Skip malformed or partial lines currently being written
            }
        }

        if (startedAt is null && lastWriteTimeUtc > DateTime.MinValue)
        {
            updatedAt = new DateTimeOffset(DateTime.SpecifyKind(lastWriteTimeUtc, DateTimeKind.Utc));
        }

        var finalTitle = !string.IsNullOrWhiteSpace(detectedTitle)
            ? detectedTitle
            : $"Session {sessionId[..Math.Min(8, sessionId.Length)]}";

        return new CachedWorkspaceSessionEntry(
            fileLength,
            lastWriteTimeUtc,
            sessionId,
            finalTitle,
            sourceBrain,
            detectedModel,
            startedAt,
            updatedAt,
            userTurns,
            llmSteps,
            totalIn,
            totalCache,
            totalOut,
            currentContext,
            peakContext,
            referencedPaths.ToList());
    }

    private static string? ExtractSessionTitle(string content)
    {
        var tagMatch = UserRequestTagRegex().Match(content);
        var raw = tagMatch.Success && tagMatch.Groups.Count > 1
            ? tagMatch.Groups[1].Value
            : content;

        return TruncateTitle(raw);
    }

    private static string TruncateTitle(string raw)
    {
        var normalized = MultiWhitespaceRegex().Replace(raw.Trim(), " ");
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        return normalized.Length > 120
            ? normalized[..117].TrimEnd() + "..."
            : normalized;
    }

    private static void ExtractPathsFromText(string content, HashSet<string> target)
    {
        foreach (Match match in OpenDocumentPathRegex().Matches(content))
        {
            if (match.Groups.Count > 1)
            {
                var candidate = match.Groups[1].Value.Trim().TrimEnd(',', ';');
                if (LooksLikeAbsolutePath(candidate))
                {
                    target.Add(candidate);
                }
            }
        }

        foreach (Match uriMatch in FileUriRegex().Matches(content))
        {
            if (uriMatch.Groups.Count > 1)
            {
                var rawPath = Uri.UnescapeDataString(uriMatch.Groups[1].Value);
                var candidate = rawPath.StartsWith('/') || (rawPath.Length > 2 && rawPath[1] == ':')
                    ? rawPath
                    : "/" + rawPath;

                if (LooksLikeAbsolutePath(candidate))
                {
                    target.Add(candidate);
                }
            }
        }
    }

    private static string UnquoteToolArg(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            try
            {
                var unescaped = JsonSerializer.Deserialize<string>(trimmed);
                if (!string.IsNullOrWhiteSpace(unescaped))
                {
                    return unescaped.Trim();
                }
            }
            catch
            {
                return trimmed[1..^1].Trim();
            }
        }

        return trimmed;
    }

    private static bool LooksLikeAbsolutePath(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length < 2)
        {
            return false;
        }

        if (candidate[0] == '/' && candidate[1] != '/')
        {
            return true;
        }

        if (candidate.Length >= 3 &&
            char.IsLetter(candidate[0]) &&
            candidate[1] == ':' &&
            (candidate[2] == '\\' || candidate[2] == '/'))
        {
            return true;
        }

        return false;
    }
}
