using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orchestrator.Infrastructure.AgentProviders.Antigravity;

public sealed record ExtractedAntigravityCredentials(
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset? ExpiryUtc,
    string? ClientId,
    string? ClientSecret,
    string DetectedSourceLocation);

public static partial class AntigravityLocalTokenExtractor
{
    // Matches Google OAuth2 short-lived Bearer access token (ya29....)
    [GeneratedRegex(@"ya29\.[A-Za-z0-9\-_\.]+", RegexOptions.Compiled)]
    private static partial Regex AccessTokenRegex();

    // Matches Google OAuth2 long-lived refresh token (1//...)
    [GeneratedRegex(@"1//[A-Za-z0-9\-_\.]+", RegexOptions.Compiled)]
    private static partial Regex RefreshTokenRegex();

    public static IReadOnlyList<string> GetCandidateCredentialPaths(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            return [Environment.ExpandEnvironmentVariables(customPath.Trim())];
        }

        var candidates = new List<string>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(appData))
        {
            // Windows / macOS Application Support / Linux .config
            candidates.Add(Path.Combine(appData, "Antigravity", "User", "globalStorage", "state.vscdb"));
            candidates.Add(Path.Combine(appData, "Antigravity IDE", "User", "globalStorage", "state.vscdb"));
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            // Antigravity CLI (.gemini/antigravity-cli or .gemini/antigravity)
            candidates.Add(Path.Combine(userProfile, ".gemini", "antigravity-cli", "antigravity-oauth-token"));
            candidates.Add(Path.Combine(userProfile, ".gemini", "antigravity-cli", "oauth_creds.json"));
            candidates.Add(Path.Combine(userProfile, ".gemini", "antigravity-cli", "settings.json"));
            candidates.Add(Path.Combine(userProfile, ".gemini", "antigravity", "antigravity-oauth-token"));
            candidates.Add(Path.Combine(userProfile, ".gemini", "antigravity", "oauth_creds.json"));

            // Wrapper tools (opencode / codexbar)
            candidates.Add(Path.Combine(userProfile, ".config", "opencode", "antigravity-accounts.json"));
            candidates.Add(Path.Combine(userProfile, ".codexbar", "antigravity", "oauth_creds.json"));

            // macOS & Linux explicit fallbacks
            candidates.Add(Path.Combine(userProfile, "Library", "Application Support", "Antigravity", "User", "globalStorage", "state.vscdb"));
            candidates.Add(Path.Combine(userProfile, ".config", "Antigravity", "User", "globalStorage", "state.vscdb"));
        }

        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static ExtractedAntigravityCredentials? TryExtractFromLocalSystem(string? customPath = null)
    {
        var candidatePaths = GetCandidateCredentialPaths(customPath);

        foreach (var path in candidatePaths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            var extracted = TryExtractFromFile(path);
            if (extracted is not null &&
                (!string.IsNullOrWhiteSpace(extracted.AccessToken) || !string.IsNullOrWhiteSpace(extracted.RefreshToken)))
            {
                return extracted;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads credentials from a local file (either state.vscdb SQLite or JSON/text file) by copying to a temporary file first
    /// with FileShare.ReadWrite | FileShare.Delete to avoid SQLITE_BUSY lock race conditions with the running Antigravity IDE.
    /// </summary>
    public static ExtractedAntigravityCredentials? TryExtractFromFile(string filePath)
    {
        string? tempCopyPath = null;
        try
        {
            tempCopyPath = Path.Combine(Path.GetTempPath(), $"agy_cred_{Guid.NewGuid():N}.tmp");
            using (var sourceStream = new FileStream(
                       filePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var destStream = new FileStream(
                       tempCopyPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None))
            {
                sourceStream.CopyTo(destStream);
            }

            var rawBytes = File.ReadAllBytes(tempCopyPath);
            var textContent = Encoding.UTF8.GetString(rawBytes);

            // 1. Try structured JSON extraction if the file is a pure JSON file
            if (textContent.TrimStart().StartsWith('{') || textContent.TrimStart().StartsWith('['))
            {
                var jsonExtracted = TryParseJsonPayload(textContent, filePath);
                if (jsonExtracted is not null)
                {
                    return jsonExtracted;
                }
            }

            // 2. Scan for tokens directly or inside base64-encoded sentinel blocks in state.vscdb
            return ScanTextAndBase64Segments(textContent, filePath);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (tempCopyPath is not null && File.Exists(tempCopyPath))
            {
                try
                {
                    File.Delete(tempCopyPath);
                }
                catch
                {
                    // Ignore cleanup errors on temp file
                }
            }
        }
    }

    private static ExtractedAntigravityCredentials? TryParseJsonPayload(string jsonText, string sourceLocation)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
            }

            string? accessToken = TryGetString(root, "accessToken") ?? TryGetString(root, "access_token");
            string? refreshToken = TryGetString(root, "refreshToken") ?? TryGetString(root, "refresh_token");
            string? clientId = TryGetString(root, "client_id") ?? TryGetString(root, "clientId");
            string? clientSecret = TryGetString(root, "client_secret") ?? TryGetString(root, "clientSecret");
            DateTimeOffset? expiryUtc = TryGetExpiry(root);

            if (!string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(refreshToken))
            {
                return new ExtractedAntigravityCredentials(
                    accessToken,
                    refreshToken,
                    expiryUtc,
                    clientId,
                    clientSecret,
                    sourceLocation);
            }
        }
        catch
        {
            // Fall through to regex scanning
        }

        return null;
    }

    private static ExtractedAntigravityCredentials? ScanTextAndBase64Segments(string content, string sourceLocation)
    {
        string? accessToken = null;
        string? refreshToken = null;

        // First look near antigravityUnifiedStateSync.oauthToken if present in state.vscdb
        var markerIndex = content.IndexOf("antigravityUnifiedStateSync.oauthToken", StringComparison.OrdinalIgnoreCase);
        var searchRegion = markerIndex >= 0
            ? content.Substring(markerIndex, Math.Min(content.Length - markerIndex, 16384))
            : content;

        var accessMatches = AccessTokenRegex().Matches(searchRegion);
        if (accessMatches.Count > 0)
        {
            accessToken = accessMatches[^1].Value;
        }

        var refreshMatches = RefreshTokenRegex().Matches(searchRegion);
        if (refreshMatches.Count > 0)
        {
            refreshToken = refreshMatches[^1].Value;
        }

        // If not found in direct ASCII inside searchRegion, try full content
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            var allAccess = AccessTokenRegex().Matches(content);
            if (allAccess.Count > 0)
            {
                accessToken = allAccess[^1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            var allRefresh = RefreshTokenRegex().Matches(content);
            if (allRefresh.Count > 0)
            {
                refreshToken = allRefresh[^1].Value;
            }
        }

        // Also check Base64 chunks near oauthTokenInfoSentinelKey or antigravityUnifiedStateSync.oauthToken
        if (string.IsNullOrWhiteSpace(accessToken) && markerIndex >= 0)
        {
            foreach (Match b64Match in Regex.Matches(searchRegion, @"[A-Za-z0-9+/]{40,}={0,2}"))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64Match.Value));
                    var innerAccess = AccessTokenRegex().Match(decoded);
                    if (innerAccess.Success)
                    {
                        accessToken = innerAccess.Value;
                    }

                    var innerRefresh = RefreshTokenRegex().Match(decoded);
                    if (innerRefresh.Success)
                    {
                        refreshToken = innerRefresh.Value;
                    }

                    if (!string.IsNullOrWhiteSpace(accessToken))
                    {
                        break;
                    }
                }
                catch
                {
                    // Ignore invalid base64 chunks
                }
            }
        }

        if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        return new ExtractedAntigravityCredentials(
            accessToken,
            refreshToken,
            null,
            null,
            null,
            sourceLocation);
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static DateTimeOffset? TryGetExpiry(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var key in new[] { "expiry", "expiry_date", "expiresAt", "expiryUtc" })
        {
            if (!element.TryGetProperty(key, out var prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var epochValue))
            {
                return epochValue > 10_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(epochValue)
                    : DateTimeOffset.FromUnixTimeSeconds(epochValue);
            }

            if (prop.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(prop.GetString(), out var parsedDate))
            {
                return parsedDate.ToUniversalTime();
            }
        }

        return null;
    }
}
