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
    DateTimeOffset? ResolvedAccessTokenExpiryUtc = null);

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
    IReadOnlyList<AgentModelQuotaDto> Models);

public interface IAgentUsageProviderService
{
    Task<Result<AgentConnectionTestResultDto>> TestConnectionAndFetchQuotaAsync(
        AgentConnectionConfig config,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);
}
