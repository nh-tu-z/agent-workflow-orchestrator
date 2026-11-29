using Orchestrator.Domain.McpServers;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Application.Common.Interfaces;

public sealed record McpConnectionTestResult(
    bool Succeeded,
    string ServerName,
    string TransportType,
    string ProtocolVersion,
    string? ServerImplementationName,
    string? ServerImplementationVersion,
    string Message,
    long LatencyMs,
    DateTimeOffset TestedAtUtc);

public sealed record McpDiscoveredToolDescriptor(
    string RemoteName,
    string DisplayName,
    string Description,
    string InputJsonSchema,
    bool? ReadOnlyHint = null,
    bool? DestructiveHint = null);

public sealed record ToolInvocationOutcome(
    bool Succeeded,
    string UniqueToolName,
    string Category,
    string RiskLevel,
    string OutputText,
    int OriginalTokens,
    int ReturnedTokens,
    int MaxOutputTokensLimit,
    bool IsTruncated,
    int CurrentPage,
    int TotalPages,
    string? NextCursor,
    long DurationMs,
    string? ErrorMessage = null);

public sealed record ToolOutputPageResult(
    string Cursor,
    string UniqueToolName,
    int CurrentPage,
    int TotalPages,
    int OriginalTokens,
    int PageTokens,
    string Content,
    string? NextCursor);

public sealed record StepApprovalDecision(
    bool Approved,
    string DecidedBy,
    string? Comment,
    DateTimeOffset DecidedAtUtc);

public interface IMcpClientService
{
    Task<McpConnectionTestResult> TestConnectionAsync(
        McpServer server,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpDiscoveredToolDescriptor>> DiscoverToolsAsync(
        McpServer server,
        CancellationToken cancellationToken = default);

    Task<(bool Succeeded, string OutputText, string? ErrorMessage)> CallToolAsync(
        McpServer server,
        string remoteToolName,
        string argumentsJson,
        CancellationToken cancellationToken = default);
}

public interface IToolExecutionService
{
    Task<ToolInvocationOutcome> InvokeToolAsync(
        string uniqueToolName,
        string argumentsJson,
        Guid? runId = null,
        string? nodeId = null,
        CancellationToken cancellationToken = default);

    Task<ToolOutputPageResult?> ReadPagedOutputAsync(
        string cursor,
        int page,
        CancellationToken cancellationToken = default);
}

public interface IWorkflowApprovalGate
{
    Task<StepApprovalDecision> WaitForApprovalAsync(
        Guid runId,
        string nodeId,
        CancellationToken cancellationToken = default);

    bool TryResolveApproval(
        Guid runId,
        string nodeId,
        bool approved,
        string decidedBy,
        string? comment = null);
}
