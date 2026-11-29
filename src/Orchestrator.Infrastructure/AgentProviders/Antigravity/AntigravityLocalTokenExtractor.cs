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
    string DetectedSourceLocation,
    string? AccountEmail = null);

public static partial class AntigravityLocalTokenExtractor
{
    // Matches Google OAuth2 short-lived Bearer access token (ya29....)
    [GeneratedRegex(@"ya29\.[A-Za-z0-9\-_\.]+", RegexOptions.Compiled)]
    private static partial Regex AccessTokenRegex();

    // Matches Google OAuth2 long-lived refresh token (1//...)
    [GeneratedRegex(@"1//[A-Za-z0-9\-_\.]+", RegexOptions.Compiled)]
    private static partial Regex RefreshTokenRegex();

    // Matches agy.onboarding.lastLoginUsername in Antigravity state.vscdb
    [GeneratedRegex(@"agy\.onboarding\.lastLoginUsername""\s*:\s*\\?""([A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,})\\?""", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex LastLoginUsernameRegex();

    // Matches standard email addresses inside credential payloads
    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled)]
    private static partial Regex EmailAddressRegex();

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
            string? accountEmail = TryGetString(root, "email")
                                   ?? TryGetString(root, "accountEmail")
                                   ?? TryGetString(root, "userEmail")
                                   ?? TryGetString(root, "username")
                                   ?? TryExtractAccountEmailFromText(jsonText);
            DateTimeOffset? expiryUtc = TryGetExpiry(root);

            if (!string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(refreshToken))
            {
                return new ExtractedAntigravityCredentials(
                    accessToken,
                    refreshToken,
                    expiryUtc,
                    clientId,
                    clientSecret,
                    sourceLocation,
                    accountEmail);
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
        DateTimeOffset? expiryUtc = null;
        string? accountEmail = TryExtractAccountEmailFromText(content);

        const string marker = "antigravityUnifiedStateSync.oauthToken";

        // 1. Scan all occurrences of antigravityUnifiedStateSync.oauthToken in state.vscdb.
        // Note: In state.vscdb, the first occurrence is often a JSON key index ("antigravityUnifiedStateSync.oauthToken":0),
        // while actual SQLite ItemTable rows appear later in the file with the Base64 value concatenated immediately after the key.
        var searchPos = 0;
        while (searchPos < content.Length)
        {
            var markerIndex = content.IndexOf(marker, searchPos, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                break;
            }

            // Start immediately AFTER the marker key so the trailing "oauthToken" ASCII characters
            // do not get concatenated onto the start of the adjacent SQLite value's Base64 payload.
            var valueStart = markerIndex + marker.Length;
            searchPos = valueStart;

            var windowLength = Math.Min(content.Length - valueStart, 16384);
            if (windowLength <= 0)
            {
                break;
            }

            var searchRegion = content.Substring(valueStart, windowLength);
            TryExtractTokensFromTextOrNestedBase64(searchRegion, maxDepth: 3, ref accessToken, ref refreshToken, ref expiryUtc);
        }

        // 2. Fallback: scan full content for direct ASCII tokens or nested Base64 blocks if still not found
        if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken))
        {
            TryExtractTokensFromTextOrNestedBase64(content, maxDepth: 3, ref accessToken, ref refreshToken, ref expiryUtc);
        }

        if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        return new ExtractedAntigravityCredentials(
            accessToken,
            refreshToken,
            expiryUtc,
            null,
            null,
            sourceLocation,
            accountEmail);
    }

    public static string? TryDetectLocalAccountEmail(string? customPath = null)
    {
        foreach (var path in GetCandidateCredentialPaths(customPath))
        {
            if (!File.Exists(path))
            {
                continue;
            }

            var extracted = TryExtractFromFile(path);
            if (!string.IsNullOrWhiteSpace(extracted?.AccountEmail))
            {
                return extracted.AccountEmail;
            }
        }

        return null;
    }

    public static string? TryExtractAccountEmailFromText(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var lastLoginMatch = LastLoginUsernameRegex().Match(content);
        if (lastLoginMatch.Success && lastLoginMatch.Groups.Count > 1)
        {
            return lastLoginMatch.Groups[1].Value.Trim();
        }

        foreach (Match emailMatch in EmailAddressRegex().Matches(content))
        {
            var candidate = emailMatch.Value.Trim();
            if (candidate.EndsWith(".gserviceaccount.com", StringComparison.OrdinalIgnoreCase) ||
                candidate.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                candidate.Contains("example.com", StringComparison.OrdinalIgnoreCase) ||
                candidate.Contains("noreply", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Recursively scans text and up to <paramref name="maxDepth"/> nested Base64 layers.
    /// Antigravity IDE's state.vscdb stores antigravityUnifiedStateSync.oauthToken as a 3-layer Base64 protobuf
    /// (Outer Topic Protobuf -> oauthTokenInfoSentinelKey Sentinel Protobuf -> OAuthTokenInfo Protobuf).
    /// </summary>
    private static void TryExtractTokensFromTextOrNestedBase64(
        string region,
        int maxDepth,
        ref string? accessToken,
        ref string? refreshToken,
        ref DateTimeOffset? expiryUtc)
    {
        var accessMatches = AccessTokenRegex().Matches(region);
        if (accessMatches.Count > 0)
        {
            accessToken = accessMatches[^1].Value;
        }

        var refreshMatches = RefreshTokenRegex().Matches(region);
        if (refreshMatches.Count > 0)
        {
            refreshToken = refreshMatches[^1].Value;
        }

        if (maxDepth <= 0)
        {
            return;
        }

        foreach (Match b64Match in Regex.Matches(region, @"[A-Za-z0-9+/]{40,}={0,2}"))
        {
            var decodedBytes = TryDecodeBase64Bytes(b64Match.Value);
            if (decodedBytes is null || decodedBytes.Length == 0)
            {
                continue;
            }

            var decoded = Encoding.UTF8.GetString(decodedBytes);
            if (string.IsNullOrEmpty(decoded))
            {
                continue;
            }

            if (TryExtractProtobufTimestampUtc(decodedBytes) is { } parsedExpiry)
            {
                expiryUtc = parsedExpiry;
            }

            TryExtractTokensFromTextOrNestedBase64(decoded, maxDepth - 1, ref accessToken, ref refreshToken, ref expiryUtc);
        }
    }

    private static byte[]? TryDecodeBase64Bytes(string candidate)
    {
        var trimmed = candidate.Trim();
        var rem = trimmed.Length % 4;
        if (rem == 1)
        {
            return null;
        }

        if (rem == 2)
        {
            trimmed += "==";
        }
        else if (rem == 3)
        {
            trimmed += "=";
        }

        try
        {
            return Convert.FromBase64String(trimmed);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts the OAuthTokenInfo field 4 (tag 0x22 = field 4 length-delimited google.protobuf.Timestamp)
    /// containing field 1 (tag 0x08 = int64 unix seconds varint).
    /// </summary>
    private static DateTimeOffset? TryExtractProtobufTimestampUtc(byte[] payload)
    {
        for (var i = 0; i < payload.Length - 4; i++)
        {
            if (payload[i] != 0x22)
            {
                continue;
            }

            int msgLen = payload[i + 1];
            if (msgLen is < 2 or > 16 || i + 2 + msgLen > payload.Length)
            {
                continue;
            }

            if (payload[i + 2] != 0x08)
            {
                continue;
            }

            long seconds = 0;
            var shift = 0;
            var pos = i + 3;
            var end = i + 2 + msgLen;

            while (pos < end && shift < 64)
            {
                var b = payload[pos++];
                seconds |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    break;
                }

                shift += 7;
            }

            // Reasonable Unix timestamp bounds (2020-01-01 to 2100-01-01)
            if (seconds is >= 1_577_836_800L and <= 4_102_444_800L)
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
        }

        return null;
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
