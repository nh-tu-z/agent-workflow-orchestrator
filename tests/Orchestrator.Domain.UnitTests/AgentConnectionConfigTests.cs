using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Infrastructure.AgentProviders.Antigravity;
using Xunit;

namespace Orchestrator.Domain.UnitTests;

public sealed class AgentConnectionConfigTests
{
    [Fact]
    public void Create_WithAntigravityAutoLocalDetect_ShouldSucceedWithDefaults()
    {
        var result = AgentConnectionConfig.Create(
            displayName: "My Antigravity Pro",
            providerType: AiAgentProviderType.Antigravity,
            credentialSource: CredentialSourceType.AutoLocalDetect);

        Assert.True(result.IsSuccess);
        Assert.Equal("My Antigravity Pro", result.Value.DisplayName);
        Assert.Equal(AiAgentProviderType.Antigravity, result.Value.ProviderType);
        Assert.Equal(CredentialSourceType.AutoLocalDetect, result.Value.CredentialSource);
        Assert.Equal(AgentConnectionConfig.DefaultGcpProjectId, result.Value.GcpProjectId);
        Assert.Equal(AgentConnectionConfig.DefaultUserAgentHeader, result.Value.UserAgentHeader);
        Assert.Equal(AgentConnectionStatus.Untested, result.Value.ConnectionStatus);
    }

    [Theory]
    [InlineData(AiAgentProviderType.Claude)]
    [InlineData(AiAgentProviderType.Cursor)]
    [InlineData(AiAgentProviderType.GitHubCopilot)]
    [InlineData(AiAgentProviderType.Codex)]
    public void Create_WithUnsupportedProvider_ShouldReturnUnsupportedProviderError(AiAgentProviderType provider)
    {
        var result = AgentConnectionConfig.Create(
            displayName: "Future Provider Config",
            providerType: provider,
            credentialSource: CredentialSourceType.AutoLocalDetect);

        Assert.True(result.IsFailure);
        Assert.Equal("AgentConfigs.UnsupportedProvider", result.Error.Code);
    }

    [Fact]
    public void Create_WithManualTokenSourceAndNoTokens_ShouldReturnManualTokenRequiredError()
    {
        var result = AgentConnectionConfig.Create(
            displayName: "Manual Antigravity",
            providerType: AiAgentProviderType.Antigravity,
            credentialSource: CredentialSourceType.ManualToken);

        Assert.True(result.IsFailure);
        Assert.Equal(AgentConfigErrors.ManualTokenRequired.Code, result.Error.Code);
    }

    [Fact]
    public void ParseFetchAvailableModelsResponse_WithProto3OmittedRemainingFraction_ShouldParseZeroPercentAndExhausted()
    {
        // Sample payload matching Section 3 Step 4 of 001-antigravity-usage-checking.md
        const string sampleJson = """
        {
          "models": {
            "gemini-2.5-pro": {
              "displayName": "Gemini 2.5 Pro",
              "quotaInfo": {
                "remainingFraction": 0.85,
                "resetTime": "2026-11-29T03:00:00Z"
              }
            },
            "claude-3-7-sonnet": {
              "displayName": "Claude 3.7 Sonnet",
              "quotaInfo": {
                "resetTime": "2026-11-29T01:30:00Z",
                "isExhausted": true
              }
            },
            "gemini-2.5-flash": {
              "displayName": "Gemini 2.5 Flash",
              "quotaInfo": {
                "resetTime": "2026-11-29T04:00:00Z"
              }
            }
          }
        }
        """;

        var models = AntigravityCloudCodeUsageService.ParseFetchAvailableModelsResponse(sampleJson);

        Assert.Equal(3, models.Count);

        var geminiPro = Assert.Single(models, m => m.ModelId == "gemini-2.5-pro");
        Assert.Equal("Gemini 2.5 Pro", geminiPro.DisplayName);
        Assert.Equal(0.85, geminiPro.RemainingFraction, precision: 2);
        Assert.Equal(85, geminiPro.RemainingPercentage);
        Assert.False(geminiPro.IsExhausted);
        Assert.NotNull(geminiPro.ResetTimeUtc);

        var claudeSonnet = Assert.Single(models, m => m.ModelId == "claude-3-7-sonnet");
        Assert.Equal(0.0, claudeSonnet.RemainingFraction);
        Assert.Equal(0, claudeSonnet.RemainingPercentage);
        Assert.True(claudeSonnet.IsExhausted);

        // Proto3 omission case: remainingFraction omitted without explicit isExhausted -> still 0% & exhausted!
        var geminiFlash = Assert.Single(models, m => m.ModelId == "gemini-2.5-flash");
        Assert.Equal(0.0, geminiFlash.RemainingFraction);
        Assert.Equal(0, geminiFlash.RemainingPercentage);
        Assert.True(geminiFlash.IsExhausted);
    }
}
