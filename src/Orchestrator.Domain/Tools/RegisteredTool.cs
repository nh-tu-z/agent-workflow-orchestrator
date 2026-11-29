using System.Text.RegularExpressions;
using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.Tools;

public enum ToolCategory
{
    Data = 0,
    Action = 1,
    AgentAsTool = 2
}

public enum ToolRiskLevel
{
    Low = 0,
    Medium = 1,
    High = 2
}

public enum ToolSourceType
{
    BuiltIn = 0,
    McpServer = 1,
    AgentAsTool = 2
}

public static class ToolOutputPolicy
{
    public const int MinOutputTokens = 256;
    public const int HardLimitMaxTokens = 25_000;
    public const int DefaultMaxOutputTokens = 25_000;
    public const int DefaultPageSizeTokens = 8_000;
}

public static class ToolRegistryErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("Tools.NotFound", $"Registered tool with ID '{id}' was not found.");

    public static Error NotFoundByName(string uniqueName) =>
        Error.NotFound("Tools.NotFoundByName", $"Registered tool '{uniqueName}' was not found in the Tool Registry.");

    public static readonly Error DuplicateUniqueName =
        Error.Conflict("Tools.DuplicateUniqueName", "A tool with the specified unique name is already registered.");

    public static readonly Error NameRequired =
        Error.Validation("Tools.NameRequired", "Tool unique name and display name are required.");

    public static readonly Error MaxOutputTokensExceeded =
        Error.Validation(
            "Tools.MaxOutputTokensExceeded",
            $"Tool max output tokens must be between {ToolOutputPolicy.MinOutputTokens} and {ToolOutputPolicy.HardLimitMaxTokens} (25,000 tokens hard cap).");

    public static Error Disabled(string uniqueName) =>
        Error.Validation("Tools.Disabled", $"Tool '{uniqueName}' is currently disabled in the Tool Registry.");
}

public sealed class RegisteredTool : AggregateRoot<Guid>
{
    private static readonly string[] HighRiskKeywords =
    [
        "delete", "remove", "drop", "destroy", "truncate", "purge", "kill", "terminate",
        "exec", "execute", "shell", "bash", "powershell", "cmd", "pay", "transfer", "deploy",
        "revoke", "grant", "chmod", "chown", "format", "wipe", "reset", "force"
    ];

    private static readonly string[] MediumRiskActionKeywords =
    [
        "create", "insert", "add", "update", "edit", "modify", "patch", "write", "save",
        "put", "post", "send", "publish", "emit", "trigger", "start", "stop", "restart",
        "upload", "commit", "push", "merge", "assign", "close", "approve", "reject"
    ];

    private static readonly string[] LowRiskDataKeywords =
    [
        "get", "list", "read", "search", "find", "query", "fetch", "inspect", "view",
        "describe", "check", "validate", "verify", "analyze", "scan", "count", "browse",
        "status", "info", "ping", "parse", "retrieve", "lookup", "diff", "explain"
    ];

    private RegisteredTool()
    {
    }

    private RegisteredTool(
        Guid id,
        string uniqueName,
        string displayName,
        string description,
        ToolSourceType sourceType,
        ToolCategory category,
        ToolRiskLevel riskLevel,
        bool requiresApproval,
        int maxOutputTokens,
        string inputJsonSchema,
        bool isEnabled,
        Guid? mcpServerId,
        string? mcpServerName,
        string? remoteToolName,
        Guid? targetAgentId) : base(id)
    {
        UniqueName = uniqueName;
        DisplayName = displayName;
        Description = description;
        SourceType = sourceType;
        Category = category;
        RiskLevel = riskLevel;
        RequiresApproval = requiresApproval;
        MaxOutputTokens = maxOutputTokens;
        InputJsonSchema = string.IsNullOrWhiteSpace(inputJsonSchema)
            ? """{"type":"object","properties":{}}"""
            : inputJsonSchema;
        IsEnabled = isEnabled;
        McpServerId = mcpServerId;
        McpServerName = mcpServerName;
        RemoteToolName = remoteToolName;
        TargetAgentId = targetAgentId;
    }

    public string UniqueName { get; private set; } = string.Empty;
    public string DisplayName { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public ToolSourceType SourceType { get; private set; } = ToolSourceType.BuiltIn;
    public ToolCategory Category { get; private set; } = ToolCategory.Data;
    public ToolRiskLevel RiskLevel { get; private set; } = ToolRiskLevel.Low;
    public bool RequiresApproval { get; private set; }
    public int MaxOutputTokens { get; private set; } = ToolOutputPolicy.DefaultMaxOutputTokens;
    public string InputJsonSchema { get; private set; } = """{"type":"object","properties":{}}""";
    public bool IsEnabled { get; private set; } = true;

    // Optional MCP or Agent bindings
    public Guid? McpServerId { get; private set; }
    public string? McpServerName { get; private set; }
    public string? RemoteToolName { get; private set; }
    public Guid? TargetAgentId { get; private set; }

    public static Result<RegisteredTool> Create(
        string uniqueName,
        string displayName,
        string description,
        ToolSourceType sourceType,
        ToolCategory category,
        ToolRiskLevel riskLevel,
        bool? requiresApproval = null,
        int maxOutputTokens = ToolOutputPolicy.DefaultMaxOutputTokens,
        string? inputJsonSchema = null,
        bool isEnabled = true,
        Guid? mcpServerId = null,
        string? mcpServerName = null,
        string? remoteToolName = null,
        Guid? targetAgentId = null)
    {
        if (string.IsNullOrWhiteSpace(uniqueName) || string.IsNullOrWhiteSpace(displayName))
        {
            return Result.Failure<RegisteredTool>(ToolRegistryErrors.NameRequired);
        }

        if (maxOutputTokens is < ToolOutputPolicy.MinOutputTokens or > ToolOutputPolicy.HardLimitMaxTokens)
        {
            return Result.Failure<RegisteredTool>(ToolRegistryErrors.MaxOutputTokensExceeded);
        }

        var normalizedUniqueName = NormalizeUniqueName(uniqueName);
        var effectiveRequiresApproval = requiresApproval ?? (riskLevel == ToolRiskLevel.High);

        var tool = new RegisteredTool(
            Guid.NewGuid(),
            normalizedUniqueName,
            displayName.Trim(),
            description?.Trim() ?? string.Empty,
            sourceType,
            category,
            riskLevel,
            effectiveRequiresApproval,
            maxOutputTokens,
            inputJsonSchema?.Trim() ?? """{"type":"object","properties":{}}""",
            isEnabled,
            mcpServerId,
            mcpServerName?.Trim(),
            remoteToolName?.Trim(),
            targetAgentId);

        return Result.Success(tool);
    }

    public Result UpdateGovernance(
        string? displayName,
        string? description,
        ToolCategory category,
        ToolRiskLevel riskLevel,
        bool? requiresApproval,
        int maxOutputTokens,
        bool isEnabled)
    {
        if (maxOutputTokens is < ToolOutputPolicy.MinOutputTokens or > ToolOutputPolicy.HardLimitMaxTokens)
        {
            return Result.Failure(ToolRegistryErrors.MaxOutputTokensExceeded);
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            DisplayName = displayName.Trim();
        }

        if (description is not null)
        {
            Description = description.Trim();
        }

        Category = category;
        RiskLevel = riskLevel;
        RequiresApproval = requiresApproval ?? (riskLevel == ToolRiskLevel.High);
        MaxOutputTokens = maxOutputTokens;
        IsEnabled = isEnabled;

        Touch();
        return Result.Success();
    }

    public void UpdateMcpSchema(string displayName, string description, string inputJsonSchema, string mcpServerName)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            DisplayName = displayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            Description = description.Trim();
        }

        if (!string.IsNullOrWhiteSpace(inputJsonSchema))
        {
            InputJsonSchema = inputJsonSchema.Trim();
        }

        McpServerName = mcpServerName.Trim();
        Touch();
    }

    public static (ToolCategory Category, ToolRiskLevel RiskLevel) InferCategoryAndRisk(
        string toolName,
        string? description = null,
        bool? readOnlyHint = null,
        bool? destructiveHint = null)
    {
        if (destructiveHint == true)
        {
            return (ToolCategory.Action, ToolRiskLevel.High);
        }

        if (readOnlyHint == true)
        {
            return (ToolCategory.Data, ToolRiskLevel.Low);
        }

        var normalized = (toolName ?? string.Empty).ToLowerInvariant();
        var tokens = Regex.Split(normalized, @"[^a-z0-9]+").Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();

        if (tokens.Any(t => HighRiskKeywords.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            return (ToolCategory.Action, ToolRiskLevel.High);
        }

        if (tokens.Any(t => MediumRiskActionKeywords.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            return (ToolCategory.Action, ToolRiskLevel.Medium);
        }

        if (tokens.Any(t => LowRiskDataKeywords.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            return (ToolCategory.Data, ToolRiskLevel.Low);
        }

        var descLower = (description ?? string.Empty).ToLowerInvariant();
        if (HighRiskKeywords.Any(k => Regex.IsMatch(descLower, $@"\b{Regex.Escape(k)}\b")))
        {
            return (ToolCategory.Action, ToolRiskLevel.High);
        }

        if (MediumRiskActionKeywords.Any(k => Regex.IsMatch(descLower, $@"\b{Regex.Escape(k)}\b")))
        {
            return (ToolCategory.Action, ToolRiskLevel.Medium);
        }

        if (readOnlyHint == false)
        {
            return (ToolCategory.Action, ToolRiskLevel.Medium);
        }

        return (ToolCategory.Data, ToolRiskLevel.Low);
    }

    public static string NormalizeUniqueName(string rawName)
    {
        var trimmed = rawName.Trim().ToLowerInvariant();
        var slug = Regex.Replace(trimmed, @"[^a-z0-9._\-]+", "_");
        return slug.Trim('_');
    }

    public static RegisteredTool Rehydrate(
        Guid id,
        string uniqueName,
        string displayName,
        string description,
        ToolSourceType sourceType,
        ToolCategory category,
        ToolRiskLevel riskLevel,
        bool requiresApproval,
        int maxOutputTokens,
        string inputJsonSchema,
        bool isEnabled,
        Guid? mcpServerId,
        string? mcpServerName,
        string? remoteToolName,
        Guid? targetAgentId,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? updatedAtUtc)
    {
        var clampedMaxTokens = Math.Clamp(
            maxOutputTokens <= 0 ? ToolOutputPolicy.DefaultMaxOutputTokens : maxOutputTokens,
            ToolOutputPolicy.MinOutputTokens,
            ToolOutputPolicy.HardLimitMaxTokens);

        return new RegisteredTool(
            id,
            uniqueName,
            displayName,
            description,
            sourceType,
            category,
            riskLevel,
            requiresApproval,
            clampedMaxTokens,
            inputJsonSchema,
            isEnabled,
            mcpServerId,
            mcpServerName,
            remoteToolName,
            targetAgentId)
        {
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = updatedAtUtc
        };
    }
}
