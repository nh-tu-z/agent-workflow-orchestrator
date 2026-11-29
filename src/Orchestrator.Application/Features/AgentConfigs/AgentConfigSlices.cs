using FluentValidation;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Common;

namespace Orchestrator.Application.Features.AgentConfigs;

public sealed record AgentConfigResponse(
    Guid Id,
    string DisplayName,
    string ProviderType,
    string CredentialSource,
    string? LocalCredentialPath,
    bool HasAccessToken,
    string? MaskedAccessToken,
    bool HasRefreshToken,
    string? MaskedRefreshToken,
    DateTimeOffset? AccessTokenExpiryUtc,
    string? OAuthClientId,
    string GcpProjectId,
    string UserAgentHeader,
    string ConnectionStatus,
    DateTimeOffset? LastTestedAtUtc,
    string? LastErrorMessage,
    bool IsActive,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static AgentConfigResponse FromDomain(AgentConnectionConfig config) =>
        new(
            config.Id,
            config.DisplayName,
            config.ProviderType.ToString(),
            config.CredentialSource.ToString(),
            config.LocalCredentialPath,
            !string.IsNullOrWhiteSpace(config.AccessToken),
            AgentConnectionConfig.MaskSecret(config.AccessToken),
            !string.IsNullOrWhiteSpace(config.RefreshToken),
            AgentConnectionConfig.MaskSecret(config.RefreshToken),
            config.AccessTokenExpiryUtc,
            config.OAuthClientId,
            config.GcpProjectId,
            config.UserAgentHeader,
            config.ConnectionStatus.ToString(),
            config.LastTestedAtUtc,
            config.LastErrorMessage,
            config.IsActive,
            config.CreatedAtUtc,
            config.UpdatedAtUtc);
}

// 1. Get Supported AI Agent Providers Slice
public sealed record GetSupportedAgentProvidersQuery : IQuery<IReadOnlyList<AgentProviderMetadataDto>>;

public sealed class GetSupportedAgentProvidersHandler
    : IQueryHandler<GetSupportedAgentProvidersQuery, IReadOnlyList<AgentProviderMetadataDto>>
{
    private static readonly IReadOnlyList<AgentProviderMetadataDto> Providers =
    [
        new(
            AiAgentProviderType.Antigravity.ToString(),
            "Google Antigravity",
            "Google DeepMind",
            "Connect to Google Antigravity IDE / CLI subscription via Cloud Code OAuth (state.vscdb, CLI token, or manual OAuth credentials).",
            true,
            "Supported"),
        new(
            AiAgentProviderType.Claude.ToString(),
            "Anthropic Claude",
            "Anthropic",
            "Claude Code & Anthropic Max/Pro subscription integration. Planned for upcoming research phase.",
            false,
            "Researching"),
        new(
            AiAgentProviderType.Cursor.ToString(),
            "Cursor AI",
            "Anysphere",
            "Cursor IDE subscription & fast request quota integration. Planned for upcoming research phase.",
            false,
            "Researching"),
        new(
            AiAgentProviderType.GitHubCopilot.ToString(),
            "GitHub Copilot",
            "GitHub / Microsoft",
            "GitHub Copilot Enterprise & Pro seat quota integration. Planned for upcoming research phase.",
            false,
            "Researching"),
        new(
            AiAgentProviderType.Codex.ToString(),
            "OpenAI Codex",
            "OpenAI",
            "OpenAI Codex CLI & ChatGPT Pro/Plus coding agent integration. Planned for upcoming research phase.",
            false,
            "Researching")
    ];

    public Task<Result<IReadOnlyList<AgentProviderMetadataDto>>> HandleAsync(
        GetSupportedAgentProvidersQuery query,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success(Providers));
}

// 2. List Agent Configs Slice
public sealed record ListAgentConfigsQuery : IQuery<IReadOnlyList<AgentConfigResponse>>;

public sealed class ListAgentConfigsHandler(IAgentConfigRepository repository)
    : IQueryHandler<ListAgentConfigsQuery, IReadOnlyList<AgentConfigResponse>>
{
    public async Task<Result<IReadOnlyList<AgentConfigResponse>>> HandleAsync(
        ListAgentConfigsQuery query,
        CancellationToken cancellationToken = default)
    {
        var list = await repository.ListAsync(cancellationToken);
        IReadOnlyList<AgentConfigResponse> response = list.Select(AgentConfigResponse.FromDomain).ToList();
        return Result.Success(response);
    }
}

// 3. Get Active Agent Config Slice
public sealed record GetActiveAgentConfigQuery : IQuery<AgentConfigResponse?>;

public sealed class GetActiveAgentConfigHandler(IAgentConfigRepository repository)
    : IQueryHandler<GetActiveAgentConfigQuery, AgentConfigResponse?>
{
    public async Task<Result<AgentConfigResponse?>> HandleAsync(
        GetActiveAgentConfigQuery query,
        CancellationToken cancellationToken = default)
    {
        var active = await repository.GetActiveAsync(cancellationToken);
        return Result.Success(active is null ? null : AgentConfigResponse.FromDomain(active));
    }
}

// 4. Get Agent Config By Id Slice
public sealed record GetAgentConfigByIdQuery(Guid Id) : IQuery<AgentConfigResponse>;

public sealed class GetAgentConfigByIdHandler(IAgentConfigRepository repository)
    : IQueryHandler<GetAgentConfigByIdQuery, AgentConfigResponse>
{
    public async Task<Result<AgentConfigResponse>> HandleAsync(
        GetAgentConfigByIdQuery query,
        CancellationToken cancellationToken = default)
    {
        var config = await repository.GetByIdAsync(query.Id, cancellationToken);
        if (config is null)
        {
            return Result.Failure<AgentConfigResponse>(AgentConfigErrors.NotFound(query.Id));
        }

        return Result.Success(AgentConfigResponse.FromDomain(config));
    }
}

// 5. Create Agent Config Slice (Single Active AI Agent enforced)
public sealed record CreateAgentConfigCommand(
    string DisplayName,
    string ProviderType,
    string CredentialSource,
    string? LocalCredentialPath,
    string? AccessToken,
    string? RefreshToken,
    string? OAuthClientId,
    string? OAuthClientSecret,
    string? GcpProjectId,
    string? UserAgentHeader) : ICommand<AgentConfigResponse>;

public sealed class CreateAgentConfigValidator : AbstractValidator<CreateAgentConfigCommand>
{
    public CreateAgentConfigValidator()
    {
        RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(120);
        RuleFor(x => x.ProviderType).NotEmpty().MaximumLength(40);
        RuleFor(x => x.CredentialSource).NotEmpty().MaximumLength(40);
        RuleFor(x => x.LocalCredentialPath).MaximumLength(500);
        RuleFor(x => x.GcpProjectId).MaximumLength(120);
        RuleFor(x => x.UserAgentHeader).MaximumLength(120);
    }
}

public sealed class CreateAgentConfigHandler(
    IAgentConfigRepository repository,
    IValidator<CreateAgentConfigCommand> validator)
    : ICommandHandler<CreateAgentConfigCommand, AgentConfigResponse>
{
    public async Task<Result<AgentConfigResponse>> HandleAsync(
        CreateAgentConfigCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            var firstError = validation.Errors[0];
            return Result.Failure<AgentConfigResponse>(
                Error.Validation($"AgentConfigs.{firstError.PropertyName}", firstError.ErrorMessage));
        }

        if (!Enum.TryParse<AiAgentProviderType>(command.ProviderType, ignoreCase: true, out var providerType))
        {
            return Result.Failure<AgentConfigResponse>(
                AgentConfigErrors.UnsupportedProvider(command.ProviderType));
        }

        if (providerType != AiAgentProviderType.Antigravity)
        {
            return Result.Failure<AgentConfigResponse>(
                AgentConfigErrors.UnsupportedProvider(providerType.ToString()));
        }

        if (!Enum.TryParse<CredentialSourceType>(command.CredentialSource, ignoreCase: true, out var credentialSource))
        {
            return Result.Failure<AgentConfigResponse>(
                Error.Validation("AgentConfigs.InvalidCredentialSource", $"Invalid credential source '{command.CredentialSource}'."));
        }

        // Only 1 AI Agent config supported at the current time
        var existingActive = await repository.GetActiveAsync(cancellationToken);
        if (existingActive is not null)
        {
            return Result.Failure<AgentConfigResponse>(AgentConfigErrors.SingleActiveConfigLimitReached);
        }

        var createResult = AgentConnectionConfig.Create(
            command.DisplayName,
            providerType,
            credentialSource,
            command.LocalCredentialPath,
            command.AccessToken,
            command.RefreshToken,
            null,
            command.OAuthClientId,
            command.OAuthClientSecret,
            command.GcpProjectId,
            command.UserAgentHeader);

        if (createResult.IsFailure)
        {
            return Result.Failure<AgentConfigResponse>(createResult.Error);
        }

        await repository.AddAsync(createResult.Value, cancellationToken);
        return Result.Success(AgentConfigResponse.FromDomain(createResult.Value));
    }
}

// 6. Update Agent Config Slice
public sealed record UpdateAgentConfigCommand(
    Guid Id,
    string DisplayName,
    string ProviderType,
    string CredentialSource,
    string? LocalCredentialPath,
    string? AccessToken,
    string? RefreshToken,
    string? OAuthClientId,
    string? OAuthClientSecret,
    string? GcpProjectId,
    string? UserAgentHeader) : ICommand<AgentConfigResponse>;

public sealed class UpdateAgentConfigHandler(IAgentConfigRepository repository)
    : ICommandHandler<UpdateAgentConfigCommand, AgentConfigResponse>
{
    public async Task<Result<AgentConfigResponse>> HandleAsync(
        UpdateAgentConfigCommand command,
        CancellationToken cancellationToken = default)
    {
        var config = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (config is null)
        {
            return Result.Failure<AgentConfigResponse>(AgentConfigErrors.NotFound(command.Id));
        }

        if (!Enum.TryParse<AiAgentProviderType>(command.ProviderType, ignoreCase: true, out var providerType) ||
            providerType != AiAgentProviderType.Antigravity)
        {
            return Result.Failure<AgentConfigResponse>(
                AgentConfigErrors.UnsupportedProvider(command.ProviderType));
        }

        if (!Enum.TryParse<CredentialSourceType>(command.CredentialSource, ignoreCase: true, out var credentialSource))
        {
            return Result.Failure<AgentConfigResponse>(
                Error.Validation("AgentConfigs.InvalidCredentialSource", $"Invalid credential source '{command.CredentialSource}'."));
        }

        var updateResult = config.UpdateDetails(
            command.DisplayName,
            providerType,
            credentialSource,
            command.LocalCredentialPath,
            command.AccessToken,
            command.RefreshToken,
            command.OAuthClientId,
            command.OAuthClientSecret,
            command.GcpProjectId,
            command.UserAgentHeader);

        if (updateResult.IsFailure)
        {
            return Result.Failure<AgentConfigResponse>(updateResult.Error);
        }

        await repository.UpdateAsync(config, cancellationToken);
        return Result.Success(AgentConfigResponse.FromDomain(config));
    }
}

// 7. Delete Agent Config Slice
public sealed record DeleteAgentConfigCommand(Guid Id) : ICommand;

public sealed class DeleteAgentConfigHandler(IAgentConfigRepository repository)
    : ICommandHandler<DeleteAgentConfigCommand>
{
    public async Task<Result> HandleAsync(
        DeleteAgentConfigCommand command,
        CancellationToken cancellationToken = default)
    {
        var config = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (config is null)
        {
            return Result.Failure(AgentConfigErrors.NotFound(command.Id));
        }

        await repository.DeleteAsync(config, cancellationToken);
        return Result.Success();
    }
}

// 8. Test Saved Agent Connection Slice
public sealed record TestSavedAgentConnectionCommand(Guid Id) : ICommand<AgentConnectionTestResultDto>;

public sealed class TestSavedAgentConnectionHandler(
    IAgentConfigRepository repository,
    IAgentUsageProviderService usageProviderService)
    : ICommandHandler<TestSavedAgentConnectionCommand, AgentConnectionTestResultDto>
{
    public async Task<Result<AgentConnectionTestResultDto>> HandleAsync(
        TestSavedAgentConnectionCommand command,
        CancellationToken cancellationToken = default)
    {
        var config = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (config is null)
        {
            return Result.Failure<AgentConnectionTestResultDto>(AgentConfigErrors.NotFound(command.Id));
        }

        var testResult = await usageProviderService.TestConnectionAndFetchQuotaAsync(
            config,
            forceRefresh: true,
            cancellationToken);

        if (testResult.IsFailure)
        {
            config.MarkConnectionTested(false, testResult.Error.Description);
            await repository.UpdateAsync(config, cancellationToken);
            return Result.Failure<AgentConnectionTestResultDto>(testResult.Error);
        }

        var value = testResult.Value;
        config.MarkConnectionTested(
            value.IsConnected,
            value.IsConnected ? null : value.Message,
            value.ResolvedAccessToken,
            value.ResolvedRefreshToken,
            value.ResolvedAccessTokenExpiryUtc);

        await repository.UpdateAsync(config, cancellationToken);
        return Result.Success(value);
    }
}

// 9. Test Preview (Unsaved Form) Agent Connection Slice
public sealed record TestPreviewAgentConnectionCommand(
    string DisplayName,
    string ProviderType,
    string CredentialSource,
    string? LocalCredentialPath,
    string? AccessToken,
    string? RefreshToken,
    string? OAuthClientId,
    string? OAuthClientSecret,
    string? GcpProjectId,
    string? UserAgentHeader) : ICommand<AgentConnectionTestResultDto>;

public sealed class TestPreviewAgentConnectionHandler(
    IAgentConfigRepository repository,
    IAgentUsageProviderService usageProviderService)
    : ICommandHandler<TestPreviewAgentConnectionCommand, AgentConnectionTestResultDto>
{
    public async Task<Result<AgentConnectionTestResultDto>> HandleAsync(
        TestPreviewAgentConnectionCommand command,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<AiAgentProviderType>(command.ProviderType, ignoreCase: true, out var providerType) ||
            providerType != AiAgentProviderType.Antigravity)
        {
            return Result.Failure<AgentConnectionTestResultDto>(
                AgentConfigErrors.UnsupportedProvider(command.ProviderType));
        }

        if (!Enum.TryParse<CredentialSourceType>(command.CredentialSource, ignoreCase: true, out var credentialSource))
        {
            return Result.Failure<AgentConnectionTestResultDto>(
                Error.Validation("AgentConfigs.InvalidCredentialSource", $"Invalid credential source '{command.CredentialSource}'."));
        }

        var existingActive = await repository.GetActiveAsync(cancellationToken);
        var effectiveAccessToken = !string.IsNullOrWhiteSpace(command.AccessToken)
            ? command.AccessToken
            : existingActive?.AccessToken;
        var effectiveRefreshToken = !string.IsNullOrWhiteSpace(command.RefreshToken)
            ? command.RefreshToken
            : existingActive?.RefreshToken;

        var tempConfigResult = AgentConnectionConfig.Create(
            string.IsNullOrWhiteSpace(command.DisplayName) ? "Antigravity Test Preview" : command.DisplayName,
            providerType,
            credentialSource,
            command.LocalCredentialPath,
            effectiveAccessToken,
            effectiveRefreshToken,
            existingActive?.AccessTokenExpiryUtc,
            command.OAuthClientId ?? existingActive?.OAuthClientId,
            command.OAuthClientSecret ?? existingActive?.OAuthClientSecret,
            command.GcpProjectId,
            command.UserAgentHeader);

        if (tempConfigResult.IsFailure)
        {
            return Result.Failure<AgentConnectionTestResultDto>(tempConfigResult.Error);
        }

        var testResult = await usageProviderService.TestConnectionAndFetchQuotaAsync(
            tempConfigResult.Value,
            forceRefresh: true,
            cancellationToken);

        if (testResult.IsSuccess && existingActive is not null)
        {
            var value = testResult.Value;
            existingActive.MarkConnectionTested(
                value.IsConnected,
                value.IsConnected ? null : value.Message,
                value.ResolvedAccessToken,
                value.ResolvedRefreshToken,
                value.ResolvedAccessTokenExpiryUtc);
            await repository.UpdateAsync(existingActive, cancellationToken);
        }

        return testResult;
    }
}

// 10. Get Active Agent Usage Limit Summary Slice (For Overview Dashboard)
public sealed record GetActiveAgentUsageQuery(bool ForceRefresh = false) : IQuery<AgentUsageSummaryDto>;

public sealed class GetActiveAgentUsageHandler(
    IAgentConfigRepository repository,
    IAgentUsageProviderService usageProviderService)
    : IQueryHandler<GetActiveAgentUsageQuery, AgentUsageSummaryDto>
{
    public async Task<Result<AgentUsageSummaryDto>> HandleAsync(
        GetActiveAgentUsageQuery query,
        CancellationToken cancellationToken = default)
    {
        var activeConfig = await repository.GetActiveAsync(cancellationToken);
        if (activeConfig is null)
        {
            return Result.Failure<AgentUsageSummaryDto>(AgentConfigErrors.ActiveConfigNotFound);
        }

        var quotaResult = await usageProviderService.TestConnectionAndFetchQuotaAsync(
            activeConfig,
            forceRefresh: query.ForceRefresh,
            cancellationToken);

        if (quotaResult.IsFailure)
        {
            activeConfig.MarkConnectionTested(false, quotaResult.Error.Description);
            await repository.UpdateAsync(activeConfig, cancellationToken);
            return Result.Failure<AgentUsageSummaryDto>(quotaResult.Error);
        }

        var testData = quotaResult.Value;
        activeConfig.MarkConnectionTested(
            testData.IsConnected,
            testData.IsConnected ? null : testData.Message,
            testData.ResolvedAccessToken,
            testData.ResolvedRefreshToken,
            testData.ResolvedAccessTokenExpiryUtc);
        await repository.UpdateAsync(activeConfig, cancellationToken);

        var models = testData.ModelsQuota;
        var totalModels = models.Count;
        var exhaustedModels = models.Count(m => m.IsExhausted);
        var availableModels = totalModels - exhaustedModels;
        var avgRemaining = totalModels > 0
            ? (int)Math.Round(models.Average(m => m.RemainingPercentage))
            : 0;

        var tokenUsage = usageProviderService.AggregateAccountTokenUsage(
            accountEmail: testData.AccountEmail,
            forceRefresh: query.ForceRefresh);

        var summary = new AgentUsageSummaryDto(
            activeConfig.Id,
            activeConfig.DisplayName,
            activeConfig.ProviderType.ToString(),
            activeConfig.ConnectionStatus.ToString(),
            testData.DetectedCredentialLocation,
            testData.TestedAtUtc,
            totalModels,
            availableModels,
            exhaustedModels,
            avgRemaining,
            models,
            AccountEmail: tokenUsage.AccountEmail ?? testData.AccountEmail,
            TokenUsage: tokenUsage);

        return Result.Success(summary);
    }
}

// 11. Get Active Account Token Usage Aggregation Slice (Token In, Cached Token, Token Out across all local Brain sessions)
public sealed record GetActiveAccountTokenUsageQuery(bool ForceRefresh = false) : IQuery<AgentAccountTokenUsageDto>;

public sealed class GetActiveAccountTokenUsageHandler(
    IAgentConfigRepository repository,
    IAgentUsageProviderService usageProviderService)
    : IQueryHandler<GetActiveAccountTokenUsageQuery, AgentAccountTokenUsageDto>
{
    public async Task<Result<AgentAccountTokenUsageDto>> HandleAsync(
        GetActiveAccountTokenUsageQuery query,
        CancellationToken cancellationToken = default)
    {
        var activeConfig = await repository.GetActiveAsync(cancellationToken);
        string? preferredEmail = null;

        // If the user gave the config display name an email address, use it as a fallback hint
        if (activeConfig is not null && activeConfig.DisplayName.Contains('@', StringComparison.Ordinal))
        {
            preferredEmail = activeConfig.DisplayName;
        }

        var usage = usageProviderService.AggregateAccountTokenUsage(
            accountEmail: preferredEmail,
            forceRefresh: query.ForceRefresh);

        return Result.Success(usage);
    }
}
