using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.AgentConfigs;

public enum AiAgentProviderType
{
    Antigravity = 1,
    Claude = 2,
    Cursor = 3,
    GitHubCopilot = 4,
    Codex = 5
}

public static class AgentProviderCapabilities
{
    public static bool IsSupported(AiAgentProviderType provider) =>
        provider is AiAgentProviderType.Antigravity or AiAgentProviderType.Claude;

    public static string DefaultGcpProjectId(AiAgentProviderType provider) =>
        provider == AiAgentProviderType.Antigravity ? AgentConnectionConfig.DefaultGcpProjectId : string.Empty;

    public static string DefaultUserAgentHeader(AiAgentProviderType provider) =>
        provider == AiAgentProviderType.Antigravity ? AgentConnectionConfig.DefaultUserAgentHeader : string.Empty;
}

public enum CredentialSourceType
{
    AutoLocalDetect = 1,
    CustomLocalFile = 2,
    ManualToken = 3
}

public enum AntigravityConnectionMode
{
    DirectApi = 1,
    AgyCli = 2
}

public enum AgyCliExecutionMode
{
    Plan = 1,
    AcceptEdits = 2,
    Auto = 3
}

public static class AgyCliExecutionModeExtensions
{
    public static string ToCliFlag(this AgyCliExecutionMode mode) => mode switch
    {
        AgyCliExecutionMode.Plan => "plan",
        AgyCliExecutionMode.AcceptEdits => "accept-edits",
        AgyCliExecutionMode.Auto => "auto",
        _ => "auto"
    };

    public static bool TryParse(string? value, out AgyCliExecutionMode mode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            mode = AgyCliExecutionMode.Auto;
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "plan":
                mode = AgyCliExecutionMode.Plan;
                return true;
            case "accept-edits":
            case "acceptedits":
                mode = AgyCliExecutionMode.AcceptEdits;
                return true;
            case "auto":
                mode = AgyCliExecutionMode.Auto;
                return true;
            default:
                mode = AgyCliExecutionMode.Auto;
                return false;
        }
    }
}

public enum AgentConnectionStatus
{
    Untested = 0,
    Connected = 1,
    Failed = 2,
    TokenExpired = 3
}

public static class AgentConfigErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("AgentConfigs.NotFound", $"AI Agent connection configuration with ID '{id}' was not found.");

    public static readonly Error ActiveConfigNotFound =
        Error.NotFound("AgentConfigs.ActiveNotFound", "No active AI Agent connection configuration exists yet.");

    public static Error UnsupportedProvider(string provider) =>
        Error.Validation(
            "AgentConfigs.UnsupportedProvider",
            $"AI Agent provider '{provider}' is not supported yet. Supported providers: Antigravity, Claude.");

    public static readonly Error SingleActiveConfigLimitReached =
        Error.Conflict(
            "AgentConfigs.SingleActiveConfigLimitReached",
            "Only one AI Agent connection configuration is allowed per provider. Please update or delete the existing configuration.");

    public static readonly Error DisplayNameRequired =
        Error.Validation("AgentConfigs.DisplayNameRequired", "Configuration display name is required.");

    public static readonly Error CustomPathRequired =
        Error.Validation(
            "AgentConfigs.CustomPathRequired",
            "A local credential file path is required when CredentialSource is set to CustomLocalFile.");

    public static readonly Error ManualTokenRequired =
        Error.Validation(
            "AgentConfigs.ManualTokenRequired",
            "An AccessToken or RefreshToken is required when CredentialSource is set to ManualToken.");

    public static Error InvalidConnectionMode(string mode) =>
        Error.Validation(
            "AgentConfigs.InvalidConnectionMode",
            $"Invalid connection mode '{mode}'. Supported modes: DirectApi, AgyCli.");

    public static Error InvalidCliExecutionMode(string mode) =>
        Error.Validation(
            "AgentConfigs.InvalidCliExecutionMode",
            $"Invalid Agy CLI execution mode '{mode}'. Supported modes: plan, accept-edits, auto.");

    public static readonly Error CliModeOnlyForAntigravity =
        Error.Validation(
            "AgentConfigs.CliModeOnlyForAntigravity",
            "AgyCli connection mode is only supported for the Antigravity provider.");

    public static readonly Error InvalidCliTimeout =
        Error.Validation(
            "AgentConfigs.InvalidCliTimeout",
            $"CLI command timeout must be between {AgentConnectionConfig.MinCliTimeoutSeconds} and {AgentConnectionConfig.MaxCliTimeoutSeconds} seconds.");
}

public sealed class AgentConnectionConfig : AggregateRoot<Guid>
{
    public const string DefaultGcpProjectId = "aicode-consumers";
    public const string DefaultUserAgentHeader = "antigravity/hub/2.24.0";
    public const string DefaultCliExecutablePath = "agy";
    public const int DefaultCliTimeoutSeconds = 120;
    public const int MinCliTimeoutSeconds = 10;
    public const int MaxCliTimeoutSeconds = 600;

    private AgentConnectionConfig()
    {
    }

    private AgentConnectionConfig(
        Guid id,
        string displayName,
        AiAgentProviderType providerType,
        AntigravityConnectionMode connectionMode,
        CredentialSourceType credentialSource,
        string? localCredentialPath,
        string? accessToken,
        string? refreshToken,
        DateTimeOffset? accessTokenExpiryUtc,
        string? oauthClientId,
        string? oauthClientSecret,
        string gcpProjectId,
        string userAgentHeader,
        string? cliExecutablePath,
        AgyCliExecutionMode cliExecutionMode,
        string? cliWorkingDirectory,
        int cliTimeoutSeconds,
        bool cliSandboxEnabled,
        bool cliSkipPermissions) : base(id)
    {
        DisplayName = displayName;
        ProviderType = providerType;
        ConnectionMode = connectionMode;
        CredentialSource = credentialSource;
        LocalCredentialPath = localCredentialPath;
        AccessToken = accessToken;
        RefreshToken = refreshToken;
        AccessTokenExpiryUtc = accessTokenExpiryUtc;
        OAuthClientId = oauthClientId;
        OAuthClientSecret = oauthClientSecret;
        GcpProjectId = gcpProjectId;
        UserAgentHeader = userAgentHeader;
        CliExecutablePath = cliExecutablePath;
        CliExecutionMode = cliExecutionMode;
        CliWorkingDirectory = cliWorkingDirectory;
        CliTimeoutSeconds = cliTimeoutSeconds;
        CliSandboxEnabled = cliSandboxEnabled;
        CliSkipPermissions = cliSkipPermissions;
        ConnectionStatus = AgentConnectionStatus.Untested;
        IsActive = true;
    }

    public string DisplayName { get; private set; } = string.Empty;
    public AiAgentProviderType ProviderType { get; private set; } = AiAgentProviderType.Antigravity;
    public AntigravityConnectionMode ConnectionMode { get; private set; } = AntigravityConnectionMode.DirectApi;
    public CredentialSourceType CredentialSource { get; private set; } = CredentialSourceType.AutoLocalDetect;
    public string? LocalCredentialPath { get; private set; }
    public string? AccessToken { get; private set; }
    public string? RefreshToken { get; private set; }
    public DateTimeOffset? AccessTokenExpiryUtc { get; private set; }
    public string? OAuthClientId { get; private set; }
    public string? OAuthClientSecret { get; private set; }
    public string GcpProjectId { get; private set; } = DefaultGcpProjectId;
    public string UserAgentHeader { get; private set; } = DefaultUserAgentHeader;
    public string? CliExecutablePath { get; private set; }
    public AgyCliExecutionMode CliExecutionMode { get; private set; } = AgyCliExecutionMode.Auto;
    public string? CliWorkingDirectory { get; private set; }
    public int CliTimeoutSeconds { get; private set; } = DefaultCliTimeoutSeconds;
    public bool CliSandboxEnabled { get; private set; } = true;
    public bool CliSkipPermissions { get; private set; }
    public AgentConnectionStatus ConnectionStatus { get; private set; } = AgentConnectionStatus.Untested;
    public DateTimeOffset? LastTestedAtUtc { get; private set; }
    public string? LastErrorMessage { get; private set; }
    public bool IsActive { get; private set; } = true;

    public static Result<AgentConnectionConfig> Create(
        string displayName,
        AiAgentProviderType providerType,
        CredentialSourceType credentialSource = CredentialSourceType.AutoLocalDetect,
        string? localCredentialPath = null,
        string? accessToken = null,
        string? refreshToken = null,
        DateTimeOffset? accessTokenExpiryUtc = null,
        string? oauthClientId = null,
        string? oauthClientSecret = null,
        string? gcpProjectId = null,
        string? userAgentHeader = null,
        AntigravityConnectionMode connectionMode = AntigravityConnectionMode.DirectApi,
        string? cliExecutablePath = null,
        AgyCliExecutionMode cliExecutionMode = AgyCliExecutionMode.Auto,
        string? cliWorkingDirectory = null,
        int? cliTimeoutSeconds = null,
        bool? cliSandboxEnabled = null,
        bool? cliSkipPermissions = null)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return Result.Failure<AgentConnectionConfig>(AgentConfigErrors.DisplayNameRequired);
        }

        if (!AgentProviderCapabilities.IsSupported(providerType))
        {
            return Result.Failure<AgentConnectionConfig>(AgentConfigErrors.UnsupportedProvider(providerType.ToString()));
        }

        if (connectionMode == AntigravityConnectionMode.AgyCli && providerType != AiAgentProviderType.Antigravity)
        {
            return Result.Failure<AgentConnectionConfig>(AgentConfigErrors.CliModeOnlyForAntigravity);
        }

        var effectiveTimeout = cliTimeoutSeconds ?? DefaultCliTimeoutSeconds;
        if (connectionMode == AntigravityConnectionMode.AgyCli &&
            (effectiveTimeout < MinCliTimeoutSeconds || effectiveTimeout > MaxCliTimeoutSeconds))
        {
            return Result.Failure<AgentConnectionConfig>(AgentConfigErrors.InvalidCliTimeout);
        }

        if (connectionMode == AntigravityConnectionMode.DirectApi)
        {
            if (credentialSource == CredentialSourceType.CustomLocalFile &&
                string.IsNullOrWhiteSpace(localCredentialPath))
            {
                return Result.Failure<AgentConnectionConfig>(AgentConfigErrors.CustomPathRequired);
            }

            if (credentialSource == CredentialSourceType.ManualToken &&
                string.IsNullOrWhiteSpace(accessToken) &&
                string.IsNullOrWhiteSpace(refreshToken))
            {
                return Result.Failure<AgentConnectionConfig>(AgentConfigErrors.ManualTokenRequired);
            }
        }

        var normalizedCliPath = connectionMode == AntigravityConnectionMode.AgyCli
            ? (string.IsNullOrWhiteSpace(cliExecutablePath) ? DefaultCliExecutablePath : cliExecutablePath.Trim())
            : (string.IsNullOrWhiteSpace(cliExecutablePath) ? null : cliExecutablePath.Trim());

        var config = new AgentConnectionConfig(
            Guid.NewGuid(),
            displayName.Trim(),
            providerType,
            connectionMode,
            credentialSource,
            string.IsNullOrWhiteSpace(localCredentialPath) ? null : localCredentialPath.Trim(),
            string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim(),
            string.IsNullOrWhiteSpace(refreshToken) ? null : refreshToken.Trim(),
            accessTokenExpiryUtc,
            string.IsNullOrWhiteSpace(oauthClientId) ? null : oauthClientId.Trim(),
            string.IsNullOrWhiteSpace(oauthClientSecret) ? null : oauthClientSecret.Trim(),
            string.IsNullOrWhiteSpace(gcpProjectId) ? AgentProviderCapabilities.DefaultGcpProjectId(providerType) : gcpProjectId.Trim(),
            string.IsNullOrWhiteSpace(userAgentHeader) ? AgentProviderCapabilities.DefaultUserAgentHeader(providerType) : userAgentHeader.Trim(),
            normalizedCliPath,
            cliExecutionMode,
            string.IsNullOrWhiteSpace(cliWorkingDirectory) ? null : cliWorkingDirectory.Trim(),
            effectiveTimeout,
            cliSandboxEnabled ?? true,
            cliSkipPermissions ?? false);

        return Result.Success(config);
    }

    public Result UpdateDetails(
        string displayName,
        AiAgentProviderType providerType,
        CredentialSourceType credentialSource,
        string? localCredentialPath,
        string? accessToken,
        string? refreshToken,
        string? oauthClientId,
        string? oauthClientSecret,
        string? gcpProjectId,
        string? userAgentHeader,
        AntigravityConnectionMode connectionMode = AntigravityConnectionMode.DirectApi,
        string? cliExecutablePath = null,
        AgyCliExecutionMode cliExecutionMode = AgyCliExecutionMode.Auto,
        string? cliWorkingDirectory = null,
        int? cliTimeoutSeconds = null,
        bool? cliSandboxEnabled = null,
        bool? cliSkipPermissions = null)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return Result.Failure(AgentConfigErrors.DisplayNameRequired);
        }

        if (!AgentProviderCapabilities.IsSupported(providerType))
        {
            return Result.Failure(AgentConfigErrors.UnsupportedProvider(providerType.ToString()));
        }

        if (connectionMode == AntigravityConnectionMode.AgyCli && providerType != AiAgentProviderType.Antigravity)
        {
            return Result.Failure(AgentConfigErrors.CliModeOnlyForAntigravity);
        }

        var effectiveTimeout = cliTimeoutSeconds ?? DefaultCliTimeoutSeconds;
        if (connectionMode == AntigravityConnectionMode.AgyCli &&
            (effectiveTimeout < MinCliTimeoutSeconds || effectiveTimeout > MaxCliTimeoutSeconds))
        {
            return Result.Failure(AgentConfigErrors.InvalidCliTimeout);
        }

        var effectiveAccessToken = !string.IsNullOrWhiteSpace(accessToken)
            ? accessToken.Trim()
            : AccessToken;

        var effectiveRefreshToken = !string.IsNullOrWhiteSpace(refreshToken)
            ? refreshToken.Trim()
            : RefreshToken;

        if (connectionMode == AntigravityConnectionMode.DirectApi)
        {
            if (credentialSource == CredentialSourceType.CustomLocalFile &&
                string.IsNullOrWhiteSpace(localCredentialPath))
            {
                return Result.Failure(AgentConfigErrors.CustomPathRequired);
            }

            if (credentialSource == CredentialSourceType.ManualToken &&
                string.IsNullOrWhiteSpace(effectiveAccessToken) &&
                string.IsNullOrWhiteSpace(effectiveRefreshToken))
            {
                return Result.Failure(AgentConfigErrors.ManualTokenRequired);
            }
        }

        var normalizedCliPath = connectionMode == AntigravityConnectionMode.AgyCli
            ? (string.IsNullOrWhiteSpace(cliExecutablePath) ? DefaultCliExecutablePath : cliExecutablePath.Trim())
            : (string.IsNullOrWhiteSpace(cliExecutablePath) ? CliExecutablePath : cliExecutablePath.Trim());
        var normalizedWorkingDir = string.IsNullOrWhiteSpace(cliWorkingDirectory) ? null : cliWorkingDirectory.Trim();
        var effectiveSandbox = cliSandboxEnabled ?? CliSandboxEnabled;
        var effectiveSkipPermissions = cliSkipPermissions ?? CliSkipPermissions;

        var credentialsChanged =
            ConnectionMode != connectionMode ||
            CredentialSource != credentialSource ||
            !string.Equals(LocalCredentialPath, localCredentialPath?.Trim(), StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(accessToken) && !string.Equals(AccessToken, accessToken.Trim(), StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(refreshToken) && !string.Equals(RefreshToken, refreshToken.Trim(), StringComparison.Ordinal)) ||
            !string.Equals(CliExecutablePath, normalizedCliPath, StringComparison.Ordinal) ||
            CliExecutionMode != cliExecutionMode ||
            !string.Equals(CliWorkingDirectory, normalizedWorkingDir, StringComparison.Ordinal) ||
            CliTimeoutSeconds != effectiveTimeout ||
            CliSandboxEnabled != effectiveSandbox ||
            CliSkipPermissions != effectiveSkipPermissions;

        DisplayName = displayName.Trim();
        ProviderType = providerType;
        ConnectionMode = connectionMode;
        CredentialSource = credentialSource;
        LocalCredentialPath = string.IsNullOrWhiteSpace(localCredentialPath) ? null : localCredentialPath.Trim();
        AccessToken = effectiveAccessToken;
        RefreshToken = effectiveRefreshToken;

        if (!string.IsNullOrWhiteSpace(oauthClientId))
        {
            OAuthClientId = oauthClientId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(oauthClientSecret))
        {
            OAuthClientSecret = oauthClientSecret.Trim();
        }

        GcpProjectId = string.IsNullOrWhiteSpace(gcpProjectId) ? AgentProviderCapabilities.DefaultGcpProjectId(providerType) : gcpProjectId.Trim();
        UserAgentHeader = string.IsNullOrWhiteSpace(userAgentHeader) ? AgentProviderCapabilities.DefaultUserAgentHeader(providerType) : userAgentHeader.Trim();
        CliExecutablePath = normalizedCliPath;
        CliExecutionMode = cliExecutionMode;
        CliWorkingDirectory = normalizedWorkingDir;
        CliTimeoutSeconds = effectiveTimeout;
        CliSandboxEnabled = effectiveSandbox;
        CliSkipPermissions = effectiveSkipPermissions;

        if (credentialsChanged)
        {
            ConnectionStatus = AgentConnectionStatus.Untested;
            LastErrorMessage = null;
        }

        Touch();
        return Result.Success();
    }

    public void MarkConnectionTested(
        bool isSuccess,
        string? errorMessage = null,
        string? cachedAccessToken = null,
        string? cachedRefreshToken = null,
        DateTimeOffset? accessTokenExpiryUtc = null)
    {
        ConnectionStatus = isSuccess
            ? AgentConnectionStatus.Connected
            : AgentConnectionStatus.Failed;
        LastTestedAtUtc = DateTimeOffset.UtcNow;
        LastErrorMessage = isSuccess ? null : errorMessage;

        if (!string.IsNullOrWhiteSpace(cachedAccessToken))
        {
            AccessToken = cachedAccessToken.Trim();
        }

        if (!string.IsNullOrWhiteSpace(cachedRefreshToken))
        {
            RefreshToken = cachedRefreshToken.Trim();
        }

        if (accessTokenExpiryUtc.HasValue)
        {
            AccessTokenExpiryUtc = accessTokenExpiryUtc;
        }

        Touch();
    }

    public static string? MaskSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return null;
        }

        var trimmed = secret.Trim();
        if (trimmed.Length <= 10)
        {
            return "****";
        }

        return $"{trimmed[..8]}...{trimmed[^4..]}";
    }
}
