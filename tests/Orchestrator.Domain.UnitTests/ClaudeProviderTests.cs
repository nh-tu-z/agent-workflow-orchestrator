using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Infrastructure.AgentProviders.Claude;
using Xunit;

namespace Orchestrator.Domain.UnitTests;

public sealed class ClaudeProviderTests
{
    [Fact]
    public void Create_WithClaudeAutoLocalDetect_ShouldSucceedWithoutAntigravityDefaults()
    {
        var result = AgentConnectionConfig.Create("Claude Max", AiAgentProviderType.Claude, CredentialSourceType.AutoLocalDetect);

        Assert.True(result.IsSuccess);
        Assert.Equal(string.Empty, result.Value.GcpProjectId);
        Assert.Equal(string.Empty, result.Value.UserAgentHeader);
    }

    [Fact]
    public void Create_WithClaudeManualTokenAndNoToken_ShouldFail()
    {
        var result = AgentConnectionConfig.Create("Claude API", AiAgentProviderType.Claude, CredentialSourceType.ManualToken);

        Assert.True(result.IsFailure);
        Assert.Equal(AgentConfigErrors.ManualTokenRequired.Code, result.Error.Code);
    }

    [Fact]
    public void ParseCredentialsJson_ShouldReadClaudeAiOauth()
    {
        const string json = """
        { "claudeAiOauth": { "accessToken": "sk-ant-oat01-abc", "refreshToken": "sk-ant-ort01-xyz",
          "expiresAt": 1893456000000, "subscriptionType": "max" } }
        """;

        var creds = ClaudeLocalCredentialReader.ParseCredentialsJson(json);

        Assert.NotNull(creds);
        Assert.Equal("sk-ant-oat01-abc", creds!.AccessToken);
        Assert.Equal("max", creds.SubscriptionType);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1893456000000), creds.ExpiryUtc);
        Assert.False(creds.IsApiKey);
    }

    [Fact]
    public void ParseCredentialsJson_WithInvalidJson_ShouldReturnNull() =>
        Assert.Null(ClaudeLocalCredentialReader.ParseCredentialsJson("not json"));

    [Fact]
    public void ParseUsageWindows_ShouldMapUtilizationToRemaining()
    {
        const string json = """
        { "five_hour": { "utilization": 37.0, "resets_at": "2026-11-29T15:00:00Z" },
          "seven_day": { "utilization": 100, "resets_at": null },
          "extra": { "foo": 1 } }
        """;

        var windows = ClaudeUsageResponseParser.ParseUsageWindows(json);

        Assert.Equal(2, windows.Count);
        Assert.Equal(63, windows[0].RemainingPercentage);
        Assert.False(windows[0].IsExhausted);
        Assert.NotNull(windows[0].ResetTimeUtc);
        Assert.True(windows[1].IsExhausted);
    }

    [Fact]
    public void AggregateAllSessions_ShouldSumUsageAndDeduplicateMessages()
    {
        var dir = Path.Combine(Path.GetTempPath(), "claude-agg-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var line1 = """{"type":"assistant","sessionId":"s1","requestId":"r1","timestamp":"2026-11-29T01:00:00Z","message":{"id":"m1","model":"claude-sonnet-4","usage":{"input_tokens":10,"cache_creation_input_tokens":5,"cache_read_input_tokens":100,"output_tokens":20}}}""";
            var line2 = """{"type":"assistant","sessionId":"s1","requestId":"r2","timestamp":"2026-11-29T01:05:00Z","message":{"id":"m2","model":"claude-sonnet-4","usage":{"input_tokens":1,"cache_read_input_tokens":50,"output_tokens":4}}}""";
            File.WriteAllLines(Path.Combine(dir, "s1.jsonl"), [line1, line1, line2, "{broken", """{"type":"user","message":{"content":"hi"}}"""]);

            var usage = ClaudeLocalTranscriptTokenAggregator.AggregateAllSessions(dir);

            Assert.Equal(1, usage.TotalSessionsCount);
            Assert.Equal(2, usage.TotalLlmStepsCount);
            Assert.Equal(16, usage.TotalInputTokens);
            Assert.Equal(150, usage.TotalCacheReadTokens);
            Assert.Equal(24, usage.TotalOutputTokens);
            Assert.Equal(51, usage.ActiveSessionContextWindowTokens);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
