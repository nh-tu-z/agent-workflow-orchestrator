using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Common;

namespace Orchestrator.Application.Common.Interfaces;

public sealed record AgentProviderMetadataDto(
    string ProviderType,
    string DisplayName,
    string Vendor,
    string Description,
    bool IsSupported,
    string StatusBadge);

public sealed record AgentModelQuotaDto(
    string ModelId,
    string DisplayName,
    double RemainingFraction,
    int RemainingPercentage,
    bool IsExhausted,
    DateTimeOffset? ResetTimeUtc);

public sealed record AgentSessionTokenSummaryDto(
    string ConversationId,
    string SourceBrain,
    string Model,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    int UserTurnsCount,
    int LlmStepsCount,
    long InputTokens,
    long CacheReadTokens,
    long TotalPromptTokens,
    long OutputTokens,
    long TotalTokens,
    double CacheHitRatePercentage,
    long CurrentContextWindowTokens,
    long PeakContextWindowTokens);

public sealed record AgentModelTokenBreakdownDto(
    string ModelId,
    int SessionsCount,
    int LlmStepsCount,
    long InputTokens,
    long CacheReadTokens,
    long TotalPromptTokens,
    long OutputTokens,
    long TotalTokens,
    double CacheHitRatePercentage);

public sealed record AgentAccountTokenUsageDto(
    string? AccountEmail,
    IReadOnlyList<string> ScannedBrainPaths,
    DateTimeOffset CalculatedAtUtc,
    int TotalSessionsCount,
    int TotalUserTurnsCount,
    int TotalLlmStepsCount,
    long TotalInputTokens,
    long TotalCacheReadTokens,
    long TotalPromptTokens,
    long TotalOutputTokens,
    long GrandTotalTokens,
    double CacheHitRatePercentage,
    double UncachedInputSharePercentage,
    long AvgInputTokensPerStep,
    long AvgCacheReadTokensPerStep,
    long AvgOutputTokensPerStep,
    long ActiveSessionContextWindowTokens,
    long PeakContextWindowTokens,
    IReadOnlyList<AgentModelTokenBreakdownDto> ModelBreakdown,
    IReadOnlyList<AgentSessionTokenSummaryDto> RecentSessions);

public sealed record AgentConnectionTestResultDto(
    bool IsConnected,
    string ProviderType,
    string CredentialSourceUsed,
    string? DetectedCredentialLocation,
    string Message,
    DateTimeOffset TestedAtUtc,
    IReadOnlyList<AgentModelQuotaDto> ModelsQuota,
    string? ResolvedAccessToken = null,
    string? ResolvedRefreshToken = null,
    DateTimeOffset? ResolvedAccessTokenExpiryUtc = null,
    string? AccountEmail = null,
    string ConnectionModeUsed = "DirectApi",
    string? CliVersion = null,
    string? ResolvedCliPath = null,
    long? ExecutionDurationMs = null);

public sealed record AgentUsageSummaryDto(
    Guid ConfigId,
    string DisplayName,
    string ProviderType,
    string ConnectionStatus,
    string? CredentialLocation,
    DateTimeOffset? LastSyncedAtUtc,
    int TotalModelsCount,
    int AvailableModelsCount,
    int ExhaustedModelsCount,
    int AverageRemainingPercentage,
    IReadOnlyList<AgentModelQuotaDto> Models,
    string? AccountEmail = null,
    AgentAccountTokenUsageDto? TokenUsage = null,
    string ConnectionMode = "DirectApi");

public sealed record AgyCliVersionInfo(
    string Version,
    string ResolvedExecutablePath,
    long DurationMs);

public sealed record AgyCliUsageResult(
    string Version,
    string ResolvedExecutablePath,
    long DurationMs,
    IReadOnlyList<AgentModelQuotaDto> ModelsQuota,
    string? RawSummary = null);

public sealed record AgyCliStreamChunk(
    string Text,
    bool IsFinal = false,
    bool IsError = false);

public interface IAgyCliRunner
{
    Task<Result<AgyCliVersionInfo>> CheckVersionAsync(
        string? executablePath = null,
        CancellationToken cancellationToken = default);

    Task<Result<AgyCliUsageResult>> FetchUsageAsync(
        AgentConnectionConfig config,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgyCliStreamChunk> ExecutePromptStreamAsync(
        AgentConnectionConfig config,
        string prompt,
        string? modelOverride = null,
        CancellationToken cancellationToken = default);
}

public interface IAgentUsageProviderService
{
    AiAgentProviderType ProviderType { get; }

    Task<Result<AgentConnectionTestResultDto>> TestConnectionAndFetchQuotaAsync(
        AgentConnectionConfig config,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    AgentAccountTokenUsageDto AggregateAccountTokenUsage(
        string? accountEmail = null,
        bool forceRefresh = false);
}

public interface IAgentUsageProviderRegistry
{
    IAgentUsageProviderService? Resolve(AiAgentProviderType providerType);
}
