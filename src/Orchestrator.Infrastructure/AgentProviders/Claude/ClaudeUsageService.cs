using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Common;

namespace Orchestrator.Infrastructure.AgentProviders.Claude;

public sealed class ClaudeUsageService(
    ILogger<ClaudeUsageService> logger,
    HttpClient? httpClient = null) : IAgentUsageProviderService
{
    public const string ModelsEndpoint = "https://api.anthropic.com/v1/models";
    public const string OAuthUsageEndpoint = "https://api.anthropic.com/api/oauth/usage";
    public const string OAuthTokenEndpoint = "https://console.anthropic.com/v1/oauth/token";
    public const string AnthropicVersion = "2023-06-01";
    public const string OAuthBetaHeader = "oauth-2025-04-20";

    // Public Claude Code OAuth client id (unofficial; overridable per config via OAuthClientId).
    public const string DefaultOAuthClientId = "9d1c250a-e61b-47c4-9fa1-ea8cd8b4b6c8";

    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ExpirySafetyBuffer = TimeSpan.FromMinutes(1);

    private sealed record CachedEntry(AgentConnectionTestResultDto Result, DateTimeOffset CachedAtUtc);

    private readonly ConcurrentDictionary<Guid, CachedEntry> _cache = new();

    private HttpClient Client => httpClient ?? SharedHttpClient;

    public AiAgentProviderType ProviderType => AiAgentProviderType.Claude;

    public async Task<Result<AgentConnectionTestResultDto>> TestConnectionAndFetchQuotaAsync(
        AgentConnectionConfig config,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (config.ProviderType != AiAgentProviderType.Claude)
        {
            return Result.Failure<AgentConnectionTestResultDto>(
                AgentConfigErrors.UnsupportedProvider(config.ProviderType.ToString()));
        }

        if (!forceRefresh &&
            _cache.TryGetValue(config.Id, out var cached) &&
            DateTimeOffset.UtcNow - cached.CachedAtUtc < CacheDuration)
        {
            return Result.Success(cached.Result);
        }

        var resolved = ResolveCredentials(config);
        if (resolved.IsFailure)
        {
            return Result.Failure<AgentConnectionTestResultDto>(resolved.Error);
        }

        var creds = resolved.Value;
        var accessToken = creds.AccessToken;
        var refreshToken = creds.RefreshToken;
        var expiry = creds.ExpiryUtc;
        var refreshed = false;

        var expired = expiry.HasValue && DateTimeOffset.UtcNow >= expiry.Value - ExpirySafetyBuffer;
        if (!creds.IsApiKey && (string.IsNullOrWhiteSpace(accessToken) || expired))
        {
            // Refreshing rotates the refresh token. For tokens owned by a local Claude Code install we never
            // refresh (it would invalidate the CLI session); the user must run Claude Code to renew it.
            var ownedByLocalCli = config.CredentialSource != CredentialSourceType.ManualToken;
            if (ownedByLocalCli || string.IsNullOrWhiteSpace(refreshToken))
            {
                return Result.Failure<AgentConnectionTestResultDto>(Error.Validation(
                    "Claude.TokenExpired",
                    "Claude OAuth access token is missing or expired. Run Claude Code (`claude`) to renew it, or provide a new token."));
            }

            var refresh = await RefreshAccessTokenAsync(
                refreshToken,
                string.IsNullOrWhiteSpace(config.OAuthClientId) ? DefaultOAuthClientId : config.OAuthClientId,
                cancellationToken);
            if (refresh.IsFailure)
            {
                return Result.Failure<AgentConnectionTestResultDto>(refresh.Error);
            }

            accessToken = refresh.Value.AccessToken;
            refreshToken = refresh.Value.RefreshToken ?? refreshToken;
            expiry = refresh.Value.ExpiryUtc;
            refreshed = true;
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return Result.Failure<AgentConnectionTestResultDto>(Error.Validation(
                "Claude.MissingCredentials",
                "No Claude credentials found. Sign in with Claude Code or provide an API key (sk-ant-...) / OAuth token."));
        }

        var isApiKey = ClaudeLocalCredentialReader.IsApiKey(accessToken);
        var call = isApiKey
            ? await GetAsync(ModelsEndpoint, accessToken, true, cancellationToken)
            : await GetAsync(OAuthUsageEndpoint, accessToken, false, cancellationToken);

        if (call.IsFailure)
        {
            return Result.Failure<AgentConnectionTestResultDto>(call.Error);
        }

        IReadOnlyList<AgentModelQuotaDto> quotas;
        string message;
        if (isApiKey)
        {
            quotas = [];
            message = $"Connected with Anthropic API key. {ClaudeUsageResponseParser.CountModels(call.Value)} model(s) available. " +
                      "API keys are pay-as-you-go; no subscription quota windows.";
        }
        else
        {
            quotas = ClaudeUsageResponseParser.ParseUsageWindows(call.Value);
            message = $"Connected with Claude {(string.IsNullOrWhiteSpace(creds.SubscriptionType) ? "subscription" : creds.SubscriptionType)}. " +
                      $"{quotas.Count} usage window(s) retrieved.";
        }

        var result = new AgentConnectionTestResultDto(
            true,
            AiAgentProviderType.Claude.ToString(),
            config.CredentialSource.ToString(),
            creds.Location,
            message,
            DateTimeOffset.UtcNow,
            quotas,
            ResolvedAccessToken: refreshed ? accessToken : null,
            ResolvedRefreshToken: refreshed ? refreshToken : null,
            ResolvedAccessTokenExpiryUtc: refreshed ? expiry : null);

        _cache[config.Id] = new CachedEntry(result, DateTimeOffset.UtcNow);
        return Result.Success(result);
    }

    public AgentAccountTokenUsageDto AggregateAccountTokenUsage(string? accountEmail = null, bool forceRefresh = false) =>
        ClaudeLocalTranscriptTokenAggregator.AggregateAllSessions(accountEmail: accountEmail);

    private static Result<ClaudeCredentials> ResolveCredentials(AgentConnectionConfig config)
    {
        switch (config.CredentialSource)
        {
            case CredentialSourceType.ManualToken:
                return Result.Success(new ClaudeCredentials(
                    config.AccessToken, config.RefreshToken, config.AccessTokenExpiryUtc, null, "Manual token"));

            case CredentialSourceType.CustomLocalFile:
            case CredentialSourceType.AutoLocalDetect:
                var custom = config.CredentialSource == CredentialSourceType.CustomLocalFile
                    ? config.LocalCredentialPath
                    : null;
                var local = ClaudeLocalCredentialReader.TryReadFromLocalSystem(custom);
                return local is not null
                    ? Result.Success(local)
                    : Result.Failure<ClaudeCredentials>(Error.Validation(
                        "Claude.CredentialsNotFound",
                        $"Claude credentials file not found ({string.Join(", ", ClaudeLocalCredentialReader.GetCandidateCredentialPaths(custom))}). " +
                        "Sign in with Claude Code or use a manual API key."));

            default:
                return Result.Failure<ClaudeCredentials>(Error.Validation(
                    "Claude.InvalidCredentialSource", "Unsupported credential source for Claude."));
        }
    }

    private async Task<Result<string>> GetAsync(string url, string token, bool apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("anthropic-version", AnthropicVersion);
        if (apiKey)
        {
            request.Headers.Add("x-api-key", token);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("anthropic-beta", OAuthBetaHeader);
        }

        try
        {
            using var response = await Client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                return Result.Success(body);
            }

            logger.LogWarning("Claude API call failed with status {Status}", (int)response.StatusCode);
            return Result.Failure<string>(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Error.Validation(
                    "Claude.Unauthorized", "Claude rejected the credentials (401/403). Token may be invalid or expired."),
                HttpStatusCode.TooManyRequests => Error.Validation(
                    "Claude.RateLimited", "Claude API rate limit reached (429). Try again shortly."),
                _ => Error.Validation("Claude.RequestFailed", $"Claude API returned HTTP {(int)response.StatusCode}.")
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Claude API request error");
            return Result.Failure<string>(Error.Validation("Claude.NetworkError", "Could not reach Anthropic API."));
        }
    }

    private sealed record RefreshedToken(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiryUtc);

    private async Task<Result<RefreshedToken>> RefreshAccessTokenAsync(
        string refreshToken, string clientId, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            grant_type = "refresh_token",
            refresh_token = refreshToken,
            client_id = clientId
        });

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, OAuthTokenEndpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var response = await Client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return Result.Failure<RefreshedToken>(Error.Validation(
                    "Claude.RefreshFailed", $"Claude OAuth token refresh failed (HTTP {(int)response.StatusCode})."));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
            if (string.IsNullOrWhiteSpace(access))
            {
                return Result.Failure<RefreshedToken>(Error.Validation(
                    "Claude.RefreshFailed", "Claude OAuth refresh response did not contain an access token."));
            }

            var newRefresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
            DateTimeOffset? expiry = root.TryGetProperty("expires_in", out var e) && e.TryGetInt64(out var secs)
                ? DateTimeOffset.UtcNow.AddSeconds(secs)
                : null;
            return Result.Success(new RefreshedToken(access, newRefresh, expiry));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Claude OAuth refresh error");
            return Result.Failure<RefreshedToken>(Error.Validation(
                "Claude.RefreshFailed", "Could not refresh Claude OAuth token."));
        }
    }
}
