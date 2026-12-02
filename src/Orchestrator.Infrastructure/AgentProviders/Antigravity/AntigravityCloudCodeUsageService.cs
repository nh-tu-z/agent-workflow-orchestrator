using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Common;

namespace Orchestrator.Infrastructure.AgentProviders.Antigravity;

public sealed class AntigravityCloudCodeUsageService(
    ILogger<AntigravityCloudCodeUsageService> logger,
    IAgyCliRunner? agyCliRunner = null,
    HttpClient? httpClient = null) : IAgentUsageProviderService
{
    public const string OAuthTokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string FetchAvailableModelsEndpoint = "https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels";

    // Environment variable names for optional default Google Antigravity OAuth2 client credentials
    public const string DefaultOAuthClientIdEnvVar = "ANTIGRAVITY_OAUTH_CLIENT_ID";
    public const string DefaultOAuthClientSecretEnvVar = "ANTIGRAVITY_OAUTH_CLIENT_SECRET";

    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private HttpClient Client => httpClient ?? SharedHttpClient;

    public AiAgentProviderType ProviderType => AiAgentProviderType.Antigravity;

    // Cache quota response for 2 minutes on background/overview reads to protect against 429 RESOURCE_EXHAUSTED
    private static readonly TimeSpan QuotaCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TokenExpirySafetyBuffer = TimeSpan.FromMinutes(5);

    private sealed record CachedQuotaEntry(
        AgentConnectionTestResultDto Result,
        DateTimeOffset CachedAtUtc);

    private readonly ConcurrentDictionary<Guid, CachedQuotaEntry> _quotaCache = new();

    public async Task<Result<AgentConnectionTestResultDto>> TestConnectionAndFetchQuotaAsync(
        AgentConnectionConfig config,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (config.ProviderType != AiAgentProviderType.Antigravity)
        {
            return Result.Failure<AgentConnectionTestResultDto>(
                AgentConfigErrors.UnsupportedProvider(config.ProviderType.ToString()));
        }

        // 1. Check short-lived cache for non-forced Overview dashboard reads
        if (!forceRefresh &&
            _quotaCache.TryGetValue(config.Id, out var cached) &&
            DateTimeOffset.UtcNow - cached.CachedAtUtc < QuotaCacheDuration)
        {
            return Result.Success(cached.Result);
        }

        // 1b. Agy CLI mode: run local `agy --version` and `agy usage --json` (no direct HTTP API calls)
        if (config.ConnectionMode == AntigravityConnectionMode.AgyCli)
        {
            if (agyCliRunner is null)
            {
                return Result.Failure<AgentConnectionTestResultDto>(
                    Error.Failure("AgyCli.RunnerNotConfigured", "IAgyCliRunner service is not registered."));
            }

            var cliUsageResult = await agyCliRunner.FetchUsageAsync(config, cancellationToken);
            if (cliUsageResult.IsFailure)
            {
                return Result.Failure<AgentConnectionTestResultDto>(cliUsageResult.Error);
            }

            var cliUsage = cliUsageResult.Value;
            var cliTestedAtUtc = DateTimeOffset.UtcNow;
            var detectedEmail = AntigravityLocalTokenExtractor.TryDetectLocalAccountEmail(null);

            var cliResultDto = new AgentConnectionTestResultDto(
                IsConnected: true,
                ProviderType: config.ProviderType.ToString(),
                CredentialSourceUsed: config.CredentialSource.ToString(),
                DetectedCredentialLocation: $"{cliUsage.ResolvedExecutablePath} (v{cliUsage.Version})",
                Message: $"Connected via Agy CLI v{cliUsage.Version} ({cliUsage.ModelsQuota.Count} quota buckets retrieved in {cliUsage.DurationMs}ms).",
                TestedAtUtc: cliTestedAtUtc,
                ModelsQuota: cliUsage.ModelsQuota,
                AccountEmail: detectedEmail,
                ConnectionModeUsed: AntigravityConnectionMode.AgyCli.ToString(),
                CliVersion: cliUsage.Version,
                ResolvedCliPath: cliUsage.ResolvedExecutablePath,
                ExecutionDurationMs: cliUsage.DurationMs);

            _quotaCache[config.Id] = new CachedQuotaEntry(cliResultDto, cliTestedAtUtc);
            return Result.Success(cliResultDto);
        }

        // 2. Resolve OAuth Credentials based on CredentialSource
        var credentialResolution = ResolveCredentials(config);
        if (credentialResolution.IsFailure)
        {
            return Result.Failure<AgentConnectionTestResultDto>(credentialResolution.Error);
        }

        var creds = credentialResolution.Value;
        var currentAccessToken = creds.AccessToken;
        var currentRefreshToken = creds.RefreshToken;
        var currentExpiryUtc = creds.ExpiryUtc;
        var effectiveClientId = !string.IsNullOrWhiteSpace(creds.ClientId)
            ? creds.ClientId
            : Environment.GetEnvironmentVariable(DefaultOAuthClientIdEnvVar) is { Length: > 0 } envClientId
                ? envClientId
                : string.Empty;
        var effectiveClientSecret = !string.IsNullOrWhiteSpace(creds.ClientSecret)
            ? creds.ClientSecret
            : Environment.GetEnvironmentVariable(DefaultOAuthClientSecretEnvVar) is { Length: > 0 } envClientSecret
                ? envClientSecret
                : string.Empty;

        // 3. Check if AccessToken is missing or expiring within 5 minutes -> Refresh via oauth2.googleapis.com/token
        var isTokenExpiring = currentExpiryUtc.HasValue &&
                              DateTimeOffset.UtcNow >= currentExpiryUtc.Value - TokenExpirySafetyBuffer;

        if ((string.IsNullOrWhiteSpace(currentAccessToken) || isTokenExpiring) &&
            !string.IsNullOrWhiteSpace(currentRefreshToken) &&
            !string.IsNullOrWhiteSpace(effectiveClientId) &&
            !string.IsNullOrWhiteSpace(effectiveClientSecret))
        {
            var refreshResult = await RefreshAccessTokenAsync(
                currentRefreshToken,
                effectiveClientId,
                effectiveClientSecret,
                cancellationToken);

            if (refreshResult.IsSuccess)
            {
                currentAccessToken = refreshResult.Value.AccessToken;
                currentExpiryUtc = refreshResult.Value.ExpiryUtc;
            }
            else if (string.IsNullOrWhiteSpace(currentAccessToken))
            {
                return Result.Failure<AgentConnectionTestResultDto>(refreshResult.Error);
            }
        }

        if (string.IsNullOrWhiteSpace(currentAccessToken))
        {
            return Result.Failure<AgentConnectionTestResultDto>(
                Error.Validation(
                    "Antigravity.MissingAccessToken",
                    "Could not obtain a valid Antigravity OAuth Access Token (ya29...). Ensure Antigravity IDE/CLI is signed in or provide a valid Access Token."));
        }

        // 4. Call Cloud Code API: POST https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels
        var fetchResult = await CallFetchAvailableModelsAsync(
            currentAccessToken,
            config.GcpProjectId,
            config.UserAgentHeader,
            cancellationToken);

        // If 401 Unauthorized and we have RefreshToken + OAuth Client metadata, try refreshing once
        if (fetchResult.IsFailure &&
            fetchResult.Error.Code == "Antigravity.Unauthorized" &&
            !string.IsNullOrWhiteSpace(currentRefreshToken) &&
            !string.IsNullOrWhiteSpace(effectiveClientId) &&
            !string.IsNullOrWhiteSpace(effectiveClientSecret))
        {
            var refreshRetry = await RefreshAccessTokenAsync(
                currentRefreshToken,
                effectiveClientId,
                effectiveClientSecret,
                cancellationToken);

            if (refreshRetry.IsSuccess)
            {
                currentAccessToken = refreshRetry.Value.AccessToken;
                currentExpiryUtc = refreshRetry.Value.ExpiryUtc;

                fetchResult = await CallFetchAvailableModelsAsync(
                    currentAccessToken,
                    config.GcpProjectId,
                    config.UserAgentHeader,
                    cancellationToken);
            }
        }

        if (fetchResult.IsFailure)
        {
            return Result.Failure<AgentConnectionTestResultDto>(fetchResult.Error);
        }

        var modelsQuota = fetchResult.Value;
        var testedAtUtc = DateTimeOffset.UtcNow;
        var resolvedAccountEmail = !string.IsNullOrWhiteSpace(creds.AccountEmail)
            ? creds.AccountEmail
            : AntigravityLocalTokenExtractor.TryDetectLocalAccountEmail(config.LocalCredentialPath);

        var resultDto = new AgentConnectionTestResultDto(
            IsConnected: true,
            ProviderType: config.ProviderType.ToString(),
            CredentialSourceUsed: config.CredentialSource.ToString(),
            DetectedCredentialLocation: creds.DetectedSourceLocation,
            Message: $"Connected to Google Antigravity Cloud Code API ({modelsQuota.Count} model quota buckets retrieved).",
            TestedAtUtc: testedAtUtc,
            ModelsQuota: modelsQuota,
            ResolvedAccessToken: currentAccessToken,
            ResolvedRefreshToken: currentRefreshToken,
            ResolvedAccessTokenExpiryUtc: currentExpiryUtc,
            AccountEmail: resolvedAccountEmail);

        _quotaCache[config.Id] = new CachedQuotaEntry(resultDto, testedAtUtc);
        return Result.Success(resultDto);
    }

    public AgentAccountTokenUsageDto AggregateAccountTokenUsage(
        string? accountEmail = null,
        bool forceRefresh = false)
    {
        return AntigravityLocalTranscriptTokenAggregator.AggregateAllSessions(
            accountEmail,
            forceRefresh);
    }

    private static Result<ExtractedAntigravityCredentials> ResolveCredentials(AgentConnectionConfig config)
    {
        if (config.CredentialSource == CredentialSourceType.ManualToken)
        {
            if (string.IsNullOrWhiteSpace(config.AccessToken) && string.IsNullOrWhiteSpace(config.RefreshToken))
            {
                return Result.Failure<ExtractedAntigravityCredentials>(AgentConfigErrors.ManualTokenRequired);
            }

            return Result.Success(new ExtractedAntigravityCredentials(
                config.AccessToken,
                config.RefreshToken,
                config.AccessTokenExpiryUtc,
                config.OAuthClientId,
                config.OAuthClientSecret,
                "Manual OAuth Token Configuration"));
        }

        if (config.CredentialSource == CredentialSourceType.CustomLocalFile)
        {
            if (string.IsNullOrWhiteSpace(config.LocalCredentialPath))
            {
                return Result.Failure<ExtractedAntigravityCredentials>(AgentConfigErrors.CustomPathRequired);
            }

            var expandedPath = Environment.ExpandEnvironmentVariables(config.LocalCredentialPath.Trim());
            if (!File.Exists(expandedPath))
            {
                return Result.Failure<ExtractedAntigravityCredentials>(
                    Error.NotFound(
                        "Antigravity.CredentialFileNotFound",
                        $"Specified local credential file was not found at '{expandedPath}'."));
            }

            var extractedCustom = AntigravityLocalTokenExtractor.TryExtractFromFile(expandedPath);
            if (extractedCustom is null)
            {
                return Result.Failure<ExtractedAntigravityCredentials>(
                    Error.Validation(
                        "Antigravity.InvalidCredentialFile",
                        $"No valid Antigravity OAuth tokens (ya29... or 1//...) could be extracted from '{expandedPath}'."));
            }

            return Result.Success(MergeWithValidCachedToken(
                extractedCustom with
                {
                    ClientId = extractedCustom.ClientId ?? config.OAuthClientId,
                    ClientSecret = extractedCustom.ClientSecret ?? config.OAuthClientSecret
                },
                config));
        }

        // AutoLocalDetect
        var extractedAuto = AntigravityLocalTokenExtractor.TryExtractFromLocalSystem();
        if (extractedAuto is not null)
        {
            return Result.Success(MergeWithValidCachedToken(
                extractedAuto with
                {
                    ClientId = extractedAuto.ClientId ?? config.OAuthClientId,
                    ClientSecret = extractedAuto.ClientSecret ?? config.OAuthClientSecret
                },
                config));
        }

        // Fallback to any previously cached token on the config entity
        if (!string.IsNullOrWhiteSpace(config.AccessToken) || !string.IsNullOrWhiteSpace(config.RefreshToken))
        {
            return Result.Success(new ExtractedAntigravityCredentials(
                config.AccessToken,
                config.RefreshToken,
                config.AccessTokenExpiryUtc,
                config.OAuthClientId,
                config.OAuthClientSecret,
                "Cached Config Token"));
        }

        var checkedLocations = string.Join(", ", AntigravityLocalTokenExtractor.GetCandidateCredentialPaths().Take(3));
        return Result.Failure<ExtractedAntigravityCredentials>(
            Error.NotFound(
                "Antigravity.LocalCredentialsNotFound",
                $"Could not auto-detect local Antigravity OAuth credentials. Checked paths including: {checkedLocations}. Sign in to Antigravity IDE/CLI or switch to Manual Token mode."));
    }

    private static ExtractedAntigravityCredentials MergeWithValidCachedToken(
        ExtractedAntigravityCredentials extracted,
        AgentConnectionConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.AccessToken) || !config.AccessTokenExpiryUtc.HasValue)
        {
            return extracted;
        }

        var now = DateTimeOffset.UtcNow;
        var cachedIsStillValid = config.AccessTokenExpiryUtc.Value - TokenExpirySafetyBuffer > now;
        var extractedIsExpiredOrNewer = !extracted.ExpiryUtc.HasValue ||
                                        extracted.ExpiryUtc.Value <= now + TokenExpirySafetyBuffer ||
                                        config.AccessTokenExpiryUtc.Value > extracted.ExpiryUtc.Value;

        if (cachedIsStillValid && extractedIsExpiredOrNewer)
        {
            return extracted with
            {
                AccessToken = config.AccessToken,
                ExpiryUtc = config.AccessTokenExpiryUtc
            };
        }

        return extracted;
    }

    private async Task<Result<(string AccessToken, DateTimeOffset ExpiryUtc)>> RefreshAccessTokenAsync(
        string refreshToken,
        string clientId,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = Client;
            using var formContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token"
            });

            using var response = await client.PostAsync(OAuthTokenEndpoint, formContent, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Antigravity OAuth token refresh failed with HTTP {StatusCode}: {Body}", (int)response.StatusCode, body);
                return Result.Failure<(string, DateTimeOffset)>(
                    Error.Failure(
                        "Antigravity.TokenRefreshFailed",
                        $"Failed to refresh Antigravity OAuth access token (HTTP {(int)response.StatusCode})."));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var newAccessToken = root.TryGetProperty("access_token", out var atProp) ? atProp.GetString() : null;
            var expiresInSeconds = root.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out var secs)
                ? secs
                : 3599;

            if (string.IsNullOrWhiteSpace(newAccessToken))
            {
                return Result.Failure<(string, DateTimeOffset)>(
                    Error.Failure("Antigravity.TokenRefreshInvalidPayload", "Google OAuth token endpoint did not return an access_token."));
            }

            return Result.Success((newAccessToken, DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception while refreshing Antigravity OAuth token.");
            return Result.Failure<(string, DateTimeOffset)>(
                Error.Failure("Antigravity.TokenRefreshException", $"OAuth token exchange error: {ex.Message}"));
        }
    }

    private async Task<Result<IReadOnlyList<AgentModelQuotaDto>>> CallFetchAvailableModelsAsync(
        string accessToken,
        string gcpProjectId,
        string userAgentHeader,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = Client;
            using var request = new HttpRequestMessage(HttpMethod.Post, FetchAvailableModelsEndpoint);

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                string.IsNullOrWhiteSpace(userAgentHeader)
                    ? AgentConnectionConfig.DefaultUserAgentHeader
                    : userAgentHeader.Trim());

            var payloadJson = JsonSerializer.Serialize(new
            {
                project = string.IsNullOrWhiteSpace(gcpProjectId)
                    ? AgentConnectionConfig.DefaultGcpProjectId
                    : gcpProjectId.Trim()
            });
            request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Result.Failure<IReadOnlyList<AgentModelQuotaDto>>(
                    Error.Failure(
                        "Antigravity.Unauthorized",
                        $"Google Cloud Code API returned HTTP {(int)response.StatusCode}. The OAuth access token may be expired or invalid."));
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return Result.Failure<IReadOnlyList<AgentModelQuotaDto>>(
                    Error.Failure(
                        "Antigravity.RateLimited",
                        "Google Cloud Code API returned HTTP 429 (RESOURCE_EXHAUSTED). Please wait before polling again."));
            }

            if (!response.IsSuccessStatusCode)
            {
                return Result.Failure<IReadOnlyList<AgentModelQuotaDto>>(
                    Error.Failure(
                        "Antigravity.ApiError",
                        $"Google Cloud Code API returned HTTP {(int)response.StatusCode}: {Truncate(responseBody, 240)}"));
            }

            var parsedModels = ParseFetchAvailableModelsResponse(responseBody);
            return Result.Success(parsedModels);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error calling Antigravity fetchAvailableModels endpoint.");
            return Result.Failure<IReadOnlyList<AgentModelQuotaDto>>(
                Error.Failure("Antigravity.NetworkError", $"Failed to reach Google Cloud Code API: {ex.Message}"));
        }
    }

    /// <summary>
    /// Parses the JSON response from POST https://cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels.
    /// IMPORTANT Proto3 Serialization Rule (Section 3, Step 4 of analysis doc):
    /// In Proto3, if remainingFraction == 0.0 (the default float/double value), the field is omitted from JSON!
    /// Therefore, if quotaInfo has resetTime or isExhausted without remainingFraction, remainingFraction MUST default to 0.0 (0% remaining).
    /// </summary>
    public static IReadOnlyList<AgentModelQuotaDto> ParseFetchAvailableModelsResponse(string jsonResponse)
    {
        if (string.IsNullOrWhiteSpace(jsonResponse))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(jsonResponse);
        var root = doc.RootElement;

        if (!root.TryGetProperty("models", out var modelsElement) ||
            modelsElement.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var results = new List<AgentModelQuotaDto>();

        foreach (var modelProperty in modelsElement.EnumerateObject())
        {
            var modelId = modelProperty.Name;
            var modelObj = modelProperty.Value;
            if (modelObj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var displayName = modelObj.TryGetProperty("displayName", out var dnProp) &&
                              dnProp.ValueKind == JsonValueKind.String &&
                              !string.IsNullOrWhiteSpace(dnProp.GetString())
                ? dnProp.GetString()!
                : modelId;

            double remainingFraction = 1.0;
            bool isExhausted = false;
            DateTimeOffset? resetTimeUtc = null;

            if (modelObj.TryGetProperty("quotaInfo", out var quotaInfo) &&
                quotaInfo.ValueKind == JsonValueKind.Object)
            {
                // Proto3 rule: if remainingFraction is omitted inside quotaInfo, default to 0.0!
                remainingFraction = quotaInfo.TryGetProperty("remainingFraction", out var rfProp) &&
                                    rfProp.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(rfProp.GetDouble(), 0.0, 1.0)
                    : 0.0;

                if (quotaInfo.TryGetProperty("isExhausted", out var exProp) &&
                    (exProp.ValueKind == JsonValueKind.True || exProp.ValueKind == JsonValueKind.False))
                {
                    isExhausted = exProp.GetBoolean();
                }

                if (quotaInfo.TryGetProperty("resetTime", out var rtProp) &&
                    rtProp.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(rtProp.GetString(), out var parsedReset))
                {
                    resetTimeUtc = parsedReset.ToUniversalTime();
                }

                if (remainingFraction <= 0.0)
                {
                    isExhausted = true;
                }
            }

            var remainingPercentage = isExhausted
                ? 0
                : (int)Math.Round(remainingFraction * 100.0);

            results.Add(new AgentModelQuotaDto(
                modelId,
                displayName,
                isExhausted ? 0.0 : remainingFraction,
                remainingPercentage,
                isExhausted,
                resetTimeUtc));
        }

        return results
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return $"{value[..maxLength]}...";
    }
}
