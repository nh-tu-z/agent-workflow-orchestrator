using System.Text.Json;

namespace Orchestrator.Infrastructure.AgentProviders.Claude;

public sealed record ClaudeCredentials(
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiryUtc,
    string? SubscriptionType,
    string? Location)
{
    public bool IsApiKey => ClaudeLocalCredentialReader.IsApiKey(AccessToken);
}

public static class ClaudeLocalCredentialReader
{
    public const string ConfigDirEnvVar = "CLAUDE_CONFIG_DIR";
    public const string CredentialsFileName = ".credentials.json";

    public static bool IsApiKey(string? token) =>
        token is not null && token.StartsWith("sk-ant-api", StringComparison.Ordinal);

    public static string GetClaudeConfigDirectory()
    {
        var env = Environment.GetEnvironmentVariable(ConfigDirEnvVar);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    public static IReadOnlyList<string> GetCandidateCredentialPaths(string? customPath = null)
    {
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            var trimmed = customPath.Trim();
            paths.Add(Directory.Exists(trimmed) ? Path.Combine(trimmed, CredentialsFileName) : trimmed);
            return paths;
        }

        paths.Add(Path.Combine(GetClaudeConfigDirectory(), CredentialsFileName));
        return paths;
    }

    public static ClaudeCredentials? TryReadFromLocalSystem(string? customPath = null)
    {
        foreach (var path in GetCandidateCredentialPaths(customPath))
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var creds = ParseCredentialsJson(File.ReadAllText(path), path);
                if (creds is not null)
                {
                    return creds;
                }
            }
            catch (IOException)
            {
                // try next candidate
            }
        }

        return null;
    }

    /// <summary>
    /// Parses Claude Code ~/.claude/.credentials.json:
    /// { "claudeAiOauth": { "accessToken", "refreshToken", "expiresAt" (unix ms), "subscriptionType" } }
    /// </summary>
    public static ClaudeCredentials? ParseCredentialsJson(string json, string? location = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var oauth = root.TryGetProperty("claudeAiOauth", out var o) && o.ValueKind == JsonValueKind.Object
                ? o
                : root;

            var access = GetString(oauth, "accessToken");
            var refresh = GetString(oauth, "refreshToken");
            if (string.IsNullOrWhiteSpace(access) && string.IsNullOrWhiteSpace(refresh))
            {
                return null;
            }

            DateTimeOffset? expiry = null;
            if (oauth.TryGetProperty("expiresAt", out var exp) && exp.ValueKind == JsonValueKind.Number &&
                exp.TryGetInt64(out var ms))
            {
                expiry = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }

            return new ClaudeCredentials(access, refresh, expiry, GetString(oauth, "subscriptionType"), location);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
