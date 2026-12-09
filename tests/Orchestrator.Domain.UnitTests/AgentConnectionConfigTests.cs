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

    [Fact]
    public void TryExtractFromFile_WithTripleBase64StateVscdbAndLeadingKeyMetadata_ShouldExtractTokensAndProtobufExpiry()
    {
        // Simulate 3-layer nested Base64 encoding used by Antigravity IDE state.vscdb:
        // Layer 3: OAuthTokenInfo protobuf payload containing ya29..., 1//..., and field 4 Timestamp (0x22, len 0x06, 0x08, varint 1795880451)
        var layer3Prefix = System.Text.Encoding.UTF8.GetBytes(
            "\n\u001cya29.a0Ad52N3_test_token_123\u0012\u0006Bearer\u001a\u00181//0g_test_refresh_45678");
        var timestampSuffix = new byte[] { 0x22, 0x06, 0x08, 0x83, 0xEC, 0xAB, 0xD8, 0x06 };
        var layer3Bytes = layer3Prefix.Concat(timestampSuffix).ToArray();
        var layer3B64 = Convert.ToBase64String(layer3Bytes);

        // Layer 2: Sentinel value containing Layer 3 Base64 string
        var layer2Raw = $"\n\u0080\u0001{layer3B64}";
        var layer2B64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(layer2Raw));

        // Layer 1: Outer topic protobuf containing oauthTokenInfoSentinelKey + Layer 2 Base64 string
        var layer1Raw = $"\n\u0019oauthTokenInfoSentinelKey\u0012\u0084\u0001{layer2B64}";
        var layer1B64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(layer1Raw));

        // Simulate state.vscdb where the first occurrence is a JSON index at the start of the file
        // and the actual SQLite row appears >32KB later with key concatenated directly to layer1B64.
        var padding = new string('.', 20000);
        var fakeVscdbContent =
            "{\"antigravityUnifiedStateSync.oauthToken\":0,\"agy.onboarding.lastLoginUsername\":\"nhtu03@gmail.com\"}" +
            padding +
            "antigravityUnifiedStateSync.oauthToken" + layer1B64;

        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, fakeVscdbContent);
            var extracted = AntigravityLocalTokenExtractor.TryExtractFromFile(tempFile);

            Assert.NotNull(extracted);
            Assert.Equal("ya29.a0Ad52N3_test_token_123", extracted.AccessToken);
            Assert.Equal("1//0g_test_refresh_45678", extracted.RefreshToken);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795880451), extracted.ExpiryUtc);
            Assert.Equal("nhtu03@gmail.com", extracted.AccountEmail);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void AggregateAllSessions_AcrossMultipleBrainDirectories_ShouldAggregateInputCacheAndOutputTokens()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"agy_brain_test_{Guid.NewGuid():N}");
        var ideBrain = Path.Combine(tempRoot, "antigravity", "brain");
        var cliBrain = Path.Combine(tempRoot, "antigravity-cli", "brain");

        var session1LogDir = Path.Combine(ideBrain, "11111111-1111-1111-1111-111111111111", ".system_generated", "logs");
        var session2LogDir = Path.Combine(cliBrain, "22222222-2222-2222-2222-222222222222", ".system_generated", "logs");

        Directory.CreateDirectory(session1LogDir);
        Directory.CreateDirectory(session2LogDir);

        try
        {
            File.WriteAllLines(
                Path.Combine(session1LogDir, "transcript.jsonl"),
                [
                    """{"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","created_at":"2026-11-29T04:00:00Z","content":"<USER_REQUEST>Hello</USER_REQUEST>"}""",
                    """{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-11-29T04:00:05Z","model":"gemini-4-argon-medium","input_tokens":10000,"cache_read_tokens":0,"output_tokens":500}""",
                    """{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-11-29T04:00:15Z","model":"gemini-4-argon-medium","input_tokens":2000,"cache_read_tokens":10000,"output_tokens":300}"""
                ]);

            File.WriteAllLines(
                Path.Combine(session2LogDir, "transcript.jsonl"),
                [
                    """{"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","created_at":"2026-11-29T05:00:00Z","content":"<USER_REQUEST>Build report</USER_REQUEST>"}""",
                    """{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-11-29T05:00:10Z","model":"gemini-2.5-pro","input_tokens":8000,"cache_read_tokens":20000,"output_tokens":1200}"""
                ]);

            var usage = AntigravityLocalTranscriptTokenAggregator.AggregateAllSessions(
                accountEmail: "nhtu03@gmail.com",
                forceRefresh: true,
                customBrainPaths: [ideBrain, cliBrain]);

            Assert.Equal("nhtu03@gmail.com", usage.AccountEmail);
            Assert.Equal(2, usage.TotalSessionsCount);
            Assert.Equal(2, usage.TotalUserTurnsCount);
            Assert.Equal(3, usage.TotalLlmStepsCount);
            Assert.Equal(20000, usage.TotalInputTokens);
            Assert.Equal(30000, usage.TotalCacheReadTokens);
            Assert.Equal(50000, usage.TotalPromptTokens);
            Assert.Equal(2000, usage.TotalOutputTokens);
            Assert.Equal(52000, usage.GrandTotalTokens);
            Assert.Equal(60.0, usage.CacheHitRatePercentage);
            Assert.Equal(40.0, usage.UncachedInputSharePercentage);
            Assert.Equal(28000, usage.PeakContextWindowTokens);
            Assert.Equal(28000, usage.ActiveSessionContextWindowTokens);
            Assert.Equal(2, usage.ModelBreakdown.Count);
            Assert.Equal(2, usage.RecentSessions.Count);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void Create_WithAntigravityAgyCliMode_ShouldSucceedWithoutTokensAndApplyCliDefaults()
    {
        var result = AgentConnectionConfig.Create(
            displayName: "Local Agy CLI",
            providerType: AiAgentProviderType.Antigravity,
            credentialSource: CredentialSourceType.ManualToken,
            connectionMode: AntigravityConnectionMode.AgyCli,
            cliExecutablePath: "  ",
            cliExecutionMode: AgyCliExecutionMode.AcceptEdits,
            cliTimeoutSeconds: 90,
            cliSandboxEnabled: true,
            cliSkipPermissions: false);

        Assert.True(result.IsSuccess);
        Assert.Equal(AntigravityConnectionMode.AgyCli, result.Value.ConnectionMode);
        Assert.Equal(AgentConnectionConfig.DefaultCliExecutablePath, result.Value.CliExecutablePath);
        Assert.Equal(AgyCliExecutionMode.AcceptEdits, result.Value.CliExecutionMode);
        Assert.Equal(90, result.Value.CliTimeoutSeconds);
        Assert.True(result.Value.CliSandboxEnabled);
        Assert.False(result.Value.CliSkipPermissions);
    }

    [Fact]
    public void Create_WithAgyCliModeForNonAntigravityProvider_ShouldReturnCliModeOnlyForAntigravityError()
    {
        var result = AgentConnectionConfig.Create(
            displayName: "Claude CLI",
            providerType: AiAgentProviderType.Claude,
            connectionMode: AntigravityConnectionMode.AgyCli);

        Assert.True(result.IsFailure);
        Assert.Equal(AgentConfigErrors.CliModeOnlyForAntigravity.Code, result.Error.Code);
    }

    [Fact]
    public void ParseAgyUsageJson_WithGroupsAndDisabledBucket_ShouldMapQuotaBucketsCorrectly()
    {
        const string sampleCliJson = """
        {
          "status": "SUCCESS",
          "response": "summary",
          "command": {
            "name": "usage",
            "data": {
              "groups": [
                {
                  "name": "Gemini Models",
                  "buckets": [
                    {
                      "id": "gemini-weekly",
                      "name": "Weekly Limit Remaining",
                      "window": "weekly",
                      "remaining_fraction": 0.76,
                      "reset_time": "2026-12-08T15:53:20Z"
                    }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    {
                      "id": "3p-5h",
                      "name": "Five Hour Limit Remaining",
                      "window": "5h",
                      "disabled": true,
                      "remaining_fraction": 1
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

        var buckets = AgyCliRunner.ParseAgyUsageJson(sampleCliJson, out var rawSummary);

        Assert.Equal("summary", rawSummary);
        Assert.Equal(2, buckets.Count);

        var weekly = Assert.Single(buckets, b => b.ModelId == "gemini-weekly");
        Assert.Equal("Gemini Models — Weekly Limit Remaining", weekly.DisplayName);
        Assert.Equal(76, weekly.RemainingPercentage);
        Assert.False(weekly.IsExhausted);
        Assert.NotNull(weekly.ResetTimeUtc);

        var disabled = Assert.Single(buckets, b => b.ModelId == "3p-5h");
        Assert.Contains("(Disabled)", disabled.DisplayName);
        Assert.Equal(0, disabled.RemainingPercentage);
        Assert.True(disabled.IsExhausted);
    }

    [Fact]
    public void ResolveExecutablePath_WithDisallowedShellCharacters_ShouldFailValidation()
    {
        var result = AgyCliRunner.ResolveExecutablePath("agy; rm -rf /");

        Assert.True(result.IsFailure);
        Assert.Equal("AgyCli.InvalidExecutablePath", result.Error.Code);
    }
}
