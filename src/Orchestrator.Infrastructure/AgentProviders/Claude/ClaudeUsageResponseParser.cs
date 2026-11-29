using System.Globalization;
using System.Text.Json;
using Orchestrator.Application.Common.Interfaces;

namespace Orchestrator.Infrastructure.AgentProviders.Claude;

public static class ClaudeUsageResponseParser
{
    private static readonly Dictionary<string, string> WindowNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["five_hour"] = "5-hour session",
        ["seven_day"] = "7-day (all models)",
        ["seven_day_opus"] = "7-day (Opus)",
        ["seven_day_sonnet"] = "7-day (Sonnet)"
    };

    /// <summary>
    /// Parses GET https://api.anthropic.com/api/oauth/usage (unofficial):
    /// { "five_hour": { "utilization": 37.0, "resets_at": "..." }, "seven_day": {...}, ... }
    /// Each window with a numeric "utilization" (percent used) becomes one quota entry.
    /// </summary>
    public static IReadOnlyList<AgentModelQuotaDto> ParseUsageWindows(string json)
    {
        var result = new List<AgentModelQuotaDto>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object ||
                    !prop.Value.TryGetProperty("utilization", out var util) ||
                    util.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                var used = Math.Clamp(util.GetDouble(), 0, 100);
                var remainingFraction = Math.Round((100 - used) / 100d, 4);

                DateTimeOffset? reset = null;
                if (prop.Value.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    reset = parsed.ToUniversalTime();
                }

                var display = WindowNames.TryGetValue(prop.Name, out var name) ? name : prop.Name;
                result.Add(new AgentModelQuotaDto(
                    prop.Name,
                    display,
                    remainingFraction,
                    (int)Math.Round(remainingFraction * 100),
                    used >= 100,
                    reset));
            }
        }
        catch (JsonException)
        {
            // Unknown payload: degrade gracefully with no windows
        }

        return result;
    }

    public static int CountModels(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.GetArrayLength()
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
