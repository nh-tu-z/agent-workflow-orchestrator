using System.Text.Json;
using Orchestrator.Application.Common.Interfaces;

namespace Orchestrator.Infrastructure.AgentProviders.Claude;

/// <summary>
/// Aggregates token usage from Claude Code local transcripts (~/.claude/projects/**/*.jsonl).
/// Only "assistant" entries carrying message.usage are counted; duplicate streaming entries are
/// de-duplicated by message.id + requestId.
/// </summary>
public static class ClaudeLocalTranscriptTokenAggregator
{
    private sealed class SessionAcc
    {
        public string SessionId = string.Empty;
        public string Model = "unknown";
        public DateTimeOffset? Started;
        public DateTimeOffset? Updated;
        public int Steps;
        public long Input, CacheRead, Output, CurrentContext, PeakContext;
    }

    private sealed class ModelAcc
    {
        public readonly HashSet<string> Sessions = [];
        public int Steps;
        public long Input, CacheRead, Output;
    }

    public static string GetProjectsDirectory() =>
        Path.Combine(ClaudeLocalCredentialReader.GetClaudeConfigDirectory(), "projects");

    public static AgentAccountTokenUsageDto AggregateAllSessions(
        string? projectsDirectory = null,
        string? accountEmail = null)
    {
        var root = projectsDirectory ?? GetProjectsDirectory();
        var scanned = new List<string>();
        var sessions = new Dictionary<string, SessionAcc>();
        var models = new Dictionary<string, ModelAcc>();
        var seen = new HashSet<string>();

        if (Directory.Exists(root))
        {
            scanned.Add(root);
            foreach (var file in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
            {
                try
                {
                    foreach (var line in File.ReadLines(file))
                    {
                        ProcessLine(line, Path.GetFileNameWithoutExtension(file), sessions, models, seen);
                    }
                }
                catch (IOException)
                {
                    // file being written by Claude Code; skip
                }
            }
        }

        return Build(scanned, sessions, models, accountEmail);
    }

    private static void ProcessLine(
        string line,
        string fallbackSessionId,
        Dictionary<string, SessionAcc> sessions,
        Dictionary<string, ModelAcc> models,
        HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("\"usage\"", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object ||
                !msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("type", out var type) && type.GetString() != "assistant")
            {
                return;
            }

            var msgId = Str(msg, "id");
            var reqId = Str(root, "requestId");
            if (msgId is not null && !seen.Add($"{msgId}:{reqId}"))
            {
                return;
            }

            var input = Num(usage, "input_tokens") + Num(usage, "cache_creation_input_tokens");
            var cacheRead = Num(usage, "cache_read_input_tokens");
            var output = Num(usage, "output_tokens");
            var model = Str(msg, "model") ?? "unknown";
            if (model == "<synthetic>")
            {
                return;
            }

            var sessionId = Str(root, "sessionId") ?? fallbackSessionId;
            DateTimeOffset? ts = DateTimeOffset.TryParse(Str(root, "timestamp"), out var t) ? t.ToUniversalTime() : null;

            if (!sessions.TryGetValue(sessionId, out var s))
            {
                s = new SessionAcc { SessionId = sessionId, Started = ts };
                sessions[sessionId] = s;
            }

            s.Model = model;
            s.Steps++;
            s.Input += input;
            s.CacheRead += cacheRead;
            s.Output += output;
            s.CurrentContext = input + cacheRead;
            s.PeakContext = Math.Max(s.PeakContext, s.CurrentContext);
            if (ts.HasValue)
            {
                s.Started = s.Started is null || ts < s.Started ? ts : s.Started;
                s.Updated = s.Updated is null || ts > s.Updated ? ts : s.Updated;
            }

            if (!models.TryGetValue(model, out var m))
            {
                m = new ModelAcc();
                models[model] = m;
            }

            m.Sessions.Add(sessionId);
            m.Steps++;
            m.Input += input;
            m.CacheRead += cacheRead;
            m.Output += output;
        }
        catch (JsonException)
        {
            // ignore malformed/partial line
        }
    }

    private static AgentAccountTokenUsageDto Build(
        List<string> scanned,
        Dictionary<string, SessionAcc> sessions,
        Dictionary<string, ModelAcc> models,
        string? accountEmail)
    {
        long input = sessions.Values.Sum(s => s.Input);
        long cache = sessions.Values.Sum(s => s.CacheRead);
        long output = sessions.Values.Sum(s => s.Output);
        var steps = sessions.Values.Sum(s => s.Steps);
        var prompt = input + cache;

        var breakdown = models
            .Select(kv => new AgentModelTokenBreakdownDto(
                kv.Key, kv.Value.Sessions.Count, kv.Value.Steps, kv.Value.Input, kv.Value.CacheRead,
                kv.Value.Input + kv.Value.CacheRead, kv.Value.Output,
                kv.Value.Input + kv.Value.CacheRead + kv.Value.Output,
                Pct(kv.Value.CacheRead, kv.Value.Input + kv.Value.CacheRead)))
            .OrderByDescending(b => b.TotalTokens)
            .ToList();

        var ordered = sessions.Values
            .OrderByDescending(s => s.Updated ?? DateTimeOffset.MinValue)
            .ToList();

        var recent = ordered.Take(20)
            .Select(s => new AgentSessionTokenSummaryDto(
                s.SessionId, "claude-code", s.Model, s.Started, s.Updated, 0, s.Steps,
                s.Input, s.CacheRead, s.Input + s.CacheRead, s.Output, s.Input + s.CacheRead + s.Output,
                Pct(s.CacheRead, s.Input + s.CacheRead), s.CurrentContext, s.PeakContext))
            .ToList();

        return new AgentAccountTokenUsageDto(
            accountEmail,
            scanned,
            DateTimeOffset.UtcNow,
            sessions.Count,
            0,
            steps,
            input,
            cache,
            prompt,
            output,
            prompt + output,
            Pct(cache, prompt),
            Pct(input, prompt),
            steps > 0 ? input / steps : 0,
            steps > 0 ? cache / steps : 0,
            steps > 0 ? output / steps : 0,
            ordered.FirstOrDefault()?.CurrentContext ?? 0,
            sessions.Values.Select(s => s.PeakContext).DefaultIfEmpty(0).Max(),
            breakdown,
            recent);
    }

    private static double Pct(long part, long total) =>
        total > 0 ? Math.Round(part * 100d / total, 2) : 0;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
