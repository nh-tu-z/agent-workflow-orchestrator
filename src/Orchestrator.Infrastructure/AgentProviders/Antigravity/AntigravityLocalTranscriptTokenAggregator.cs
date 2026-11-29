using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orchestrator.Application.Common.Interfaces;

namespace Orchestrator.Infrastructure.AgentProviders.Antigravity;

/// <summary>
/// Scans all local Antigravity brain directories (~/.gemini/antigravity/brain and ~/.gemini/antigravity-cli/brain)
/// and aggregates Token In (input_tokens), Cached Token (cache_read_tokens), and Token Out (output_tokens)
/// across all conversation sessions for the active Antigravity account.
/// </summary>
public static partial class AntigravityLocalTranscriptTokenAggregator
{
    [GeneratedRegex(@"changed setting `Model Selection` from .*? to ([^\.\r\n]+)", RegexOptions.Compiled)]
    private static partial Regex ModelSelectionSettingRegex();

    private sealed record CachedTranscriptFileEntry(
        long FileLength,
        DateTime LastWriteTimeUtc,
        ParsedSessionTranscript Session,
        IReadOnlyDictionary<string, ModelAccumulator> PerModelStats);

    private sealed record ParsedSessionTranscript(
        string ConversationId,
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
        long PeakContextWindowTokens);

    private sealed class ModelAccumulator
    {
        public int LlmStepsCount { get; set; }
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
    }

    private static readonly ConcurrentDictionary<string, CachedTranscriptFileEntry> FileCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<(string BrainPath, string SourceLabel)> GetCandidateBrainDirectories(
        IEnumerable<string>? customBrainPaths = null)
    {
        if (customBrainPaths is not null)
        {
            return customBrainPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => (Path.GetFullPath(Environment.ExpandEnvironmentVariables(p.Trim())), "Custom Brain"))
                .DistinctBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var results = new List<(string BrainPath, string SourceLabel)>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var agyIdeBrain = Path.Combine(userProfile, ".gemini", "antigravity", "brain");
            var agyCliBrain = Path.Combine(userProfile, ".gemini", "antigravity-cli", "brain");

            results.Add((agyIdeBrain, "Antigravity IDE"));
            results.Add((agyCliBrain, "Antigravity CLI"));
        }

        return results;
    }

    public static AgentAccountTokenUsageDto AggregateAllSessions(
        string? accountEmail = null,
        bool forceRefresh = false,
        IEnumerable<string>? customBrainPaths = null)
    {
        if (forceRefresh)
        {
            FileCache.Clear();
        }

        var resolvedEmail = !string.IsNullOrWhiteSpace(accountEmail)
            ? accountEmail.Trim()
            : AntigravityLocalTokenExtractor.TryDetectLocalAccountEmail();

        var candidateBrains = GetCandidateBrainDirectories(customBrainPaths);
        var existingBrains = candidateBrains
            .Where(b => Directory.Exists(b.BrainPath))
            .ToList();

        var scannedBrainPaths = existingBrains
            .Select(b => b.BrainPath)
            .ToList();

        var seenConversationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessionSummaries = new List<AgentSessionTokenSummaryDto>();
        var modelBreakdownMap = new Dictionary<string, (HashSet<string> Sessions, ModelAccumulator Acc)>(
            StringComparer.OrdinalIgnoreCase);

        long totalIn = 0;
        long totalCache = 0;
        long totalOut = 0;
        int totalTurns = 0;
        int totalSteps = 0;
        long peakContextWindow = 0;

        foreach (var (brainPath, sourceLabel) in existingBrains)
        {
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
                var convId = Path.GetFileName(sessionDir);
                if (string.IsNullOrWhiteSpace(convId) || !seenConversationIds.Add(convId))
                {
                    continue;
                }

                var transcriptPath = Path.Combine(sessionDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(transcriptPath))
                {
                    continue;
                }

                var parsedEntry = TryGetOrParseTranscriptFile(transcriptPath, convId, sourceLabel);
                if (parsedEntry is null)
                {
                    continue;
                }

                var s = parsedEntry.Session;
                var promptTokens = s.InputTokens + s.CacheReadTokens;
                var sessionTotalTokens = promptTokens + s.OutputTokens;
                var sessionHitRate = promptTokens > 0
                    ? Math.Round((double)s.CacheReadTokens / promptTokens * 100.0, 1)
                    : 0.0;

                totalIn += s.InputTokens;
                totalCache += s.CacheReadTokens;
                totalOut += s.OutputTokens;
                totalTurns += s.UserTurnsCount;
                totalSteps += s.LlmStepsCount;

                if (s.PeakContextWindowTokens > peakContextWindow)
                {
                    peakContextWindow = s.PeakContextWindowTokens;
                }

                sessionSummaries.Add(new AgentSessionTokenSummaryDto(
                    s.ConversationId,
                    s.SourceBrain,
                    s.Model,
                    s.StartedAtUtc,
                    s.UpdatedAtUtc,
                    s.UserTurnsCount,
                    s.LlmStepsCount,
                    s.InputTokens,
                    s.CacheReadTokens,
                    promptTokens,
                    s.OutputTokens,
                    sessionTotalTokens,
                    sessionHitRate,
                    s.CurrentContextWindowTokens,
                    s.PeakContextWindowTokens));

                foreach (var (modelId, modelAcc) in parsedEntry.PerModelStats)
                {
                    if (!modelBreakdownMap.TryGetValue(modelId, out var agg))
                    {
                        agg = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new ModelAccumulator());
                        modelBreakdownMap[modelId] = agg;
                    }

                    agg.Sessions.Add(s.ConversationId);
                    agg.Acc.LlmStepsCount += modelAcc.LlmStepsCount;
                    agg.Acc.InputTokens += modelAcc.InputTokens;
                    agg.Acc.CacheReadTokens += modelAcc.CacheReadTokens;
                    agg.Acc.OutputTokens += modelAcc.OutputTokens;
                }
            }
        }

        var orderedSessions = sessionSummaries
            .OrderByDescending(s => s.UpdatedAtUtc ?? s.StartedAtUtc ?? DateTimeOffset.MinValue)
            .ToList();

        var activeSessionContextWindow = orderedSessions.FirstOrDefault()?.CurrentContextWindowTokens ?? 0;
        var totalPrompt = totalIn + totalCache;
        var grandTotal = totalPrompt + totalOut;
        var cacheHitRatePct = totalPrompt > 0
            ? Math.Round((double)totalCache / totalPrompt * 100.0, 1)
            : 0.0;
        var uncachedSharePct = totalPrompt > 0
            ? Math.Round(100.0 - cacheHitRatePct, 1)
            : 0.0;

        var avgInPerStep = totalSteps > 0 ? (long)Math.Round((double)totalIn / totalSteps) : 0;
        var avgCachePerStep = totalSteps > 0 ? (long)Math.Round((double)totalCache / totalSteps) : 0;
        var avgOutPerStep = totalSteps > 0 ? (long)Math.Round((double)totalOut / totalSteps) : 0;

        var modelBreakdowns = modelBreakdownMap
            .Select(kvp =>
            {
                var modelId = kvp.Key;
                var sessionsCount = kvp.Value.Sessions.Count;
                var acc = kvp.Value.Acc;
                var mPrompt = acc.InputTokens + acc.CacheReadTokens;
                var mTotal = mPrompt + acc.OutputTokens;
                var mHitRate = mPrompt > 0
                    ? Math.Round((double)acc.CacheReadTokens / mPrompt * 100.0, 1)
                    : 0.0;

                return new AgentModelTokenBreakdownDto(
                    modelId,
                    sessionsCount,
                    acc.LlmStepsCount,
                    acc.InputTokens,
                    acc.CacheReadTokens,
                    mPrompt,
                    acc.OutputTokens,
                    mTotal,
                    mHitRate);
            })
            .OrderByDescending(m => m.TotalTokens)
            .ToList();

        return new AgentAccountTokenUsageDto(
            AccountEmail: resolvedEmail,
            ScannedBrainPaths: scannedBrainPaths,
            CalculatedAtUtc: DateTimeOffset.UtcNow,
            TotalSessionsCount: orderedSessions.Count,
            TotalUserTurnsCount: totalTurns,
            TotalLlmStepsCount: totalSteps,
            TotalInputTokens: totalIn,
            TotalCacheReadTokens: totalCache,
            TotalPromptTokens: totalPrompt,
            TotalOutputTokens: totalOut,
            GrandTotalTokens: grandTotal,
            CacheHitRatePercentage: cacheHitRatePct,
            UncachedInputSharePercentage: uncachedSharePct,
            AvgInputTokensPerStep: avgInPerStep,
            AvgCacheReadTokensPerStep: avgCachePerStep,
            AvgOutputTokensPerStep: avgOutPerStep,
            ActiveSessionContextWindowTokens: activeSessionContextWindow,
            PeakContextWindowTokens: peakContextWindow,
            ModelBreakdown: modelBreakdowns,
            RecentSessions: orderedSessions.Take(10).ToList());
    }

    private static CachedTranscriptFileEntry? TryGetOrParseTranscriptFile(
        string transcriptPath,
        string conversationId,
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

            if (FileCache.TryGetValue(transcriptPath, out var cached) &&
                cached.FileLength == length &&
                cached.LastWriteTimeUtc == lastWriteUtc)
            {
                return cached;
            }

            var parsed = ParseTranscriptFile(transcriptPath, conversationId, sourceBrain, length, lastWriteUtc);
            if (parsed is not null)
            {
                FileCache[transcriptPath] = parsed;
            }

            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static CachedTranscriptFileEntry? ParseTranscriptFile(
        string transcriptPath,
        string conversationId,
        string sourceBrain,
        long fileLength,
        DateTime lastWriteTimeUtc)
    {
        DateTimeOffset? startedAt = null;
        DateTimeOffset? updatedAt = null;
        string detectedModel = "gemini-default";
        int userTurns = 0;
        int llmSteps = 0;
        long totalIn = 0;
        long totalCache = 0;
        long totalOut = 0;
        long currentContext = 0;
        long peakContext = 0;

        var perModel = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);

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
                            var modelMatch = ModelSelectionSettingRegex().Match(contentText);
                            if (modelMatch.Success && modelMatch.Groups.Count > 1)
                            {
                                detectedModel = modelMatch.Groups[1].Value.Trim();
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

                    if (!perModel.TryGetValue(stepModel, out var acc))
                    {
                        acc = new ModelAccumulator();
                        perModel[stepModel] = acc;
                    }

                    acc.LlmStepsCount++;
                    acc.InputTokens += inTok;
                    acc.CacheReadTokens += cacheTok;
                    acc.OutputTokens += outTok;
                }
            }
            catch
            {
                // Skip malformed or partial line currently being written
            }
        }

        if (startedAt is null && lastWriteTimeUtc > DateTime.MinValue)
        {
            updatedAt = new DateTimeOffset(DateTime.SpecifyKind(lastWriteTimeUtc, DateTimeKind.Utc));
        }

        var session = new ParsedSessionTranscript(
            conversationId,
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
            peakContext);

        return new CachedTranscriptFileEntry(
            fileLength,
            lastWriteTimeUtc,
            session,
            perModel);
    }
}
