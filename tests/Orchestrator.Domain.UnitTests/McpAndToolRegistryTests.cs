using System.Text;
using Orchestrator.Domain.Executions;
using Orchestrator.Domain.McpServers;
using Orchestrator.Domain.Tools;
using Orchestrator.Infrastructure.Tools;
using Xunit;

namespace Orchestrator.Domain.UnitTests;

public sealed class McpAndToolRegistryTests
{
    [Theory]
    [InlineData("read_file", null, true, false, ToolCategory.Data, ToolRiskLevel.Low)]
    [InlineData("list_directory", null, null, null, ToolCategory.Data, ToolRiskLevel.Low)]
    [InlineData("create_pull_request_comment", null, null, null, ToolCategory.Action, ToolRiskLevel.Medium)]
    [InlineData("delete_database_table", null, false, true, ToolCategory.Action, ToolRiskLevel.High)]
    [InlineData("execute_shell_command", null, null, null, ToolCategory.Action, ToolRiskLevel.High)]
    public void InferCategoryAndRisk_ShouldClassifyDataAndActionWithCorrectRiskLevel(
        string toolName,
        string? description,
        bool? readOnlyHint,
        bool? destructiveHint,
        ToolCategory expectedCategory,
        ToolRiskLevel expectedRiskLevel)
    {
        var (category, riskLevel) = RegisteredTool.InferCategoryAndRisk(
            toolName,
            description,
            readOnlyHint,
            destructiveHint);

        Assert.Equal(expectedCategory, category);
        Assert.Equal(expectedRiskLevel, riskLevel);
    }

    [Fact]
    public void RegisteredTool_Create_ShouldRejectMaxOutputTokensAbove25000()
    {
        var result = RegisteredTool.Create(
            uniqueName: "mcp.logs.dump_all",
            displayName: "Dump All Logs",
            description: "Attempt to configure > 25,000 tokens",
            sourceType: ToolSourceType.McpServer,
            category: ToolCategory.Data,
            riskLevel: ToolRiskLevel.Low,
            maxOutputTokens: 30_000);

        Assert.True(result.IsFailure);
        Assert.Equal("Tools.MaxOutputTokensExceeded", result.Error.Code);
    }

    [Fact]
    public void RegisteredTool_CreateWithHighRisk_ShouldDefaultRequiresApprovalToTrue()
    {
        var result = RegisteredTool.Create(
            uniqueName: "mcp.prod.drop_cluster",
            displayName: "Drop Cluster",
            description: "High risk destructive action",
            sourceType: ToolSourceType.McpServer,
            category: ToolCategory.Action,
            riskLevel: ToolRiskLevel.High);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.RequiresApproval);
        Assert.Equal(ToolOutputPolicy.HardLimitMaxTokens, result.Value.MaxOutputTokens);
    }

    [Fact]
    public void McpServer_ValidateTransport_ShouldRequireCommandForStdioAndUrlForHttp()
    {
        var invalidStdio = McpServer.Create(
            name: "Invalid Stdio",
            description: "Missing command",
            transportType: McpTransportType.Stdio,
            command: "   ");

        Assert.True(invalidStdio.IsFailure);
        Assert.Equal("McpServers.StdioCommandRequired", invalidStdio.Error.Code);

        var invalidHttp = McpServer.Create(
            name: "Invalid SSE",
            description: "Missing URL",
            transportType: McpTransportType.Sse,
            endpointUrl: "not-a-valid-url");

        Assert.True(invalidHttp.IsFailure);
        Assert.Equal("McpServers.EndpointUrlRequired", invalidHttp.Error.Code);
    }

    [Fact]
    public void ToolOutputPaginationCache_WhenOutputExceeds25kTokens_ShouldTruncateAndPaginateWithCursor()
    {
        var cache = new ToolOutputPaginationCache();
        var sb = new StringBuilder(140_000);
        for (var i = 1; i <= 1600; i++)
        {
            sb.AppendLine($"[LINE_{i:D4}] {{\"event\":\"benchmark_trace\",\"payload\":\"Detailed context output line {i} for verifying strict < 25,000 token budget enforcement\"}}");
        }

        var largePayload = sb.ToString();
        var normalized = cache.NormalizeAndPaginate("mcp.logs.query", largePayload, 25_000);

        Assert.True(normalized.OriginalTokens > 25_000);
        Assert.True(normalized.IsTruncated);
        Assert.True(normalized.ReturnedTokens <= 25_000);
        Assert.Equal(1, normalized.CurrentPage);
        Assert.True(normalized.TotalPages >= 2);
        Assert.NotNull(normalized.NextCursor);

        var page2 = cache.GetPage(normalized.NextCursor!, 2);
        Assert.NotNull(page2);
        Assert.Equal(2, page2!.CurrentPage);
        Assert.True(page2.PageTokens <= 25_000);
        Assert.Contains("page: 2/", page2.Content);
    }

    [Fact]
    public async Task InMemoryWorkflowApprovalGate_ShouldPauseUntilOperatorResolvesDecision()
    {
        var gate = new InMemoryWorkflowApprovalGate();
        var runId = Guid.NewGuid();
        var nodeId = "tool_high_risk_1";

        var waitTask = gate.WaitForApprovalAsync(runId, nodeId);
        Assert.False(waitTask.IsCompleted);

        var resolved = gate.TryResolveApproval(runId, nodeId, approved: true, decidedBy: "lead-architect", comment: "Approved for staging");
        Assert.True(resolved);

        var decision = await waitTask;
        Assert.True(decision.Approved);
        Assert.Equal("lead-architect", decision.DecidedBy);
        Assert.Equal("Approved for staging", decision.Comment);
    }
}
