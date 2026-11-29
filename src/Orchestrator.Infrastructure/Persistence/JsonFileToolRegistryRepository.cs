using System.Text.Json;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Infrastructure.Persistence;

public sealed class JsonFileToolRegistryRepository : IToolRegistryRepository
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storageFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, RegisteredTool>? _cache;

    public JsonFileToolRegistryRepository(string? storageFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(storageFilePath))
        {
            _storageFilePath = Path.GetFullPath(storageFilePath);
        }
        else
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var baseDir = !string.IsNullOrWhiteSpace(userProfile)
                ? Path.Combine(userProfile, ".agent-workflow-orchestrator")
                : Path.Combine(AppContext.BaseDirectory, ".data");

            _storageFilePath = Path.Combine(baseDir, "tool-registry.json");
        }
    }

    public async Task<IReadOnlyList<RegisteredTool>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values
                .OrderBy(t => t.Category)
                .ThenBy(t => t.RiskLevel)
                .ThenBy(t => t.UniqueName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RegisteredTool?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map.TryGetValue(id, out var tool);
            return tool;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RegisteredTool?> GetByUniqueNameAsync(string uniqueName, CancellationToken cancellationToken = default)
    {
        var normalized = RegisteredTool.NormalizeUniqueName(uniqueName);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values.FirstOrDefault(t =>
                string.Equals(t.UniqueName, normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.RemoteToolName, normalized, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ExistsByUniqueNameAsync(
        string uniqueName,
        Guid? excludeId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = RegisteredTool.NormalizeUniqueName(uniqueName);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values.Any(t =>
                (!excludeId.HasValue || t.Id != excludeId.Value) &&
                string.Equals(t.UniqueName, normalized, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddAsync(RegisteredTool tool, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map[tool.Id] = tool;
            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(RegisteredTool tool, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map[tool.Id] = tool;
            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertBatchAsync(IEnumerable<RegisteredTool> tools, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            foreach (var tool in tools)
            {
                var existing = map.Values.FirstOrDefault(t =>
                    t.Id == tool.Id ||
                    string.Equals(t.UniqueName, tool.UniqueName, StringComparison.OrdinalIgnoreCase));

                if (existing is not null && existing.Id != tool.Id)
                {
                    map.Remove(existing.Id);
                }

                map[tool.Id] = tool;
            }

            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(RegisteredTool tool, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            if (map.Remove(tool.Id))
            {
                await PersistUnsafeAsync(map, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteByMcpServerIdAsync(Guid mcpServerId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            var toRemove = map.Values.Where(t => t.McpServerId == mcpServerId).Select(t => t.Id).ToList();
            if (toRemove.Count > 0)
            {
                foreach (var id in toRemove)
                {
                    map.Remove(id);
                }

                await PersistUnsafeAsync(map, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteByTargetAgentIdAsync(Guid targetAgentId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            var toRemove = map.Values.Where(t => t.TargetAgentId == targetAgentId).Select(t => t.Id).ToList();
            if (toRemove.Count > 0)
            {
                foreach (var id in toRemove)
                {
                    map.Remove(id);
                }

                await PersistUnsafeAsync(map, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<Guid, RegisteredTool>> EnsureLoadedUnsafeAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
        {
            return _cache;
        }

        _cache = new Dictionary<Guid, RegisteredTool>();

        if (!File.Exists(_storageFilePath))
        {
            SeedDefaultTools(_cache);
            await PersistUnsafeAsync(_cache, cancellationToken);
            return _cache;
        }

        try
        {
            await using var stream = new FileStream(
                _storageFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);

            var records = await JsonSerializer.DeserializeAsync<List<StoredToolRecord>>(
                stream,
                SerializerOptions,
                cancellationToken);

            if (records is not null)
            {
                foreach (var r in records)
                {
                    if (r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.UniqueName))
                    {
                        continue;
                    }

                    Enum.TryParse<ToolSourceType>(r.SourceType, ignoreCase: true, out var sourceType);
                    Enum.TryParse<ToolCategory>(r.Category, ignoreCase: true, out var category);
                    Enum.TryParse<ToolRiskLevel>(r.RiskLevel, ignoreCase: true, out var riskLevel);

                    var tool = RegisteredTool.Rehydrate(
                        r.Id,
                        r.UniqueName,
                        string.IsNullOrWhiteSpace(r.DisplayName) ? r.UniqueName : r.DisplayName,
                        r.Description ?? string.Empty,
                        sourceType,
                        category,
                        riskLevel,
                        r.RequiresApproval,
                        r.MaxOutputTokens,
                        r.InputJsonSchema ?? """{"type":"object","properties":{}}""",
                        r.IsEnabled,
                        r.McpServerId,
                        r.McpServerName,
                        r.RemoteToolName,
                        r.TargetAgentId,
                        r.CreatedAtUtc,
                        r.UpdatedAtUtc);

                    _cache[tool.Id] = tool;
                }
            }

            if (_cache.Count == 0)
            {
                SeedDefaultTools(_cache);
                await PersistUnsafeAsync(_cache, cancellationToken);
            }
        }
        catch
        {
            SeedDefaultTools(_cache);
        }

        return _cache;
    }

    private static void SeedDefaultTools(Dictionary<Guid, RegisteredTool> map)
    {
        var defaults = new[]
        {
            RegisteredTool.Create(
                uniqueName: "web_search",
                displayName: "Web & Documentation Search",
                description: "Read-only retrieval tool that searches indexed technical documentation and architecture references.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 25_000,
                inputJsonSchema: """{"type":"object","properties":{"query":{"type":"string","description":"Search query"},"topK":{"type":"integer","default":5}},"required":["query"]}""").Value,

            RegisteredTool.Create(
                uniqueName: "schema_validator",
                displayName: "JSON & OpenAPI Schema Validator",
                description: "Read-only validation tool that checks payload conformance against JSON Schema or OpenAPI v3 specifications.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 16_000,
                inputJsonSchema: """{"type":"object","properties":{"payload":{"type":"string"},"schema":{"type":"string"}},"required":["payload"]}""").Value,

            RegisteredTool.Create(
                uniqueName: "doc_retriever",
                displayName: "Knowledge Base Document Retriever",
                description: "Fetches technical specifications and benchmark datasets with automatic 25k token pagination protection.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 25_000,
                inputJsonSchema: """{"type":"object","properties":{"topic":{"type":"string"},"simulateLargeDataset":{"type":"boolean","description":"Set true to simulate >30,000 token output for pagination testing"}},"required":["topic"]}""").Value,

            RegisteredTool.Create(
                uniqueName: "code_analyzer",
                displayName: "Static AST & Complexity Analyzer",
                description: "Read-only static code analyzer for cyclomatic complexity, dependency layering, and Clean Architecture rules.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 20_000,
                inputJsonSchema: """{"type":"object","properties":{"path":{"type":"string","description":"Target workspace directory or file path"}}}""").Value,

            RegisteredTool.Create(
                uniqueName: "security_scanner",
                displayName: "OWASP & Secret Leak Scanner",
                description: "Scans code artifacts and prompts for exposed credentials, PII, and OWASP Top 10 vulnerabilities.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 20_000,
                inputJsonSchema: """{"type":"object","properties":{"target":{"type":"string"}}}""").Value,

            RegisteredTool.Create(
                uniqueName: "policy_checker",
                displayName: "Governance Policy & Compliance Checker",
                description: "Verifies execution plans against enterprise governance policies and token budgets.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 12_000,
                inputJsonSchema: """{"type":"object","properties":{"artifact":{"type":"string"}}}""").Value,

            RegisteredTool.Create(
                uniqueName: "builtin.read_paged_output",
                displayName: "Read Paginated Tool Output Cursor",
                description: "Fetches subsequent pages when a previous tool output was truncated to stay under the 25,000 token context protection limit.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Data,
                riskLevel: ToolRiskLevel.Low,
                requiresApproval: false,
                maxOutputTokens: 25_000,
                inputJsonSchema: """{"type":"object","properties":{"cursor":{"type":"string","description":"Pagination cursor returned by a truncated tool call"},"page":{"type":"integer","default":2}},"required":["cursor","page"]}""").Value,

            RegisteredTool.Create(
                uniqueName: "git_branch_writer",
                displayName: "Git Feature Branch & Patch Writer",
                description: "Action tool with reversible side-effects: creates a feature branch or writes staged patch files in the workspace.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Action,
                riskLevel: ToolRiskLevel.Medium,
                requiresApproval: false,
                maxOutputTokens: 16_000,
                inputJsonSchema: """{"type":"object","properties":{"branchName":{"type":"string"},"patchSummary":{"type":"string"}},"required":["branchName"]}""").Value,

            RegisteredTool.Create(
                uniqueName: "production_db_migration_executor",
                displayName: "Production Database Migration & Destructive SQL Executor",
                description: "High-risk action tool that executes DDL/DML migrations or destructive schema changes. Enforces HITL WaitingForApproval safeguard before execution.",
                sourceType: ToolSourceType.BuiltIn,
                category: ToolCategory.Action,
                riskLevel: ToolRiskLevel.High,
                requiresApproval: true,
                maxOutputTokens: 25_000,
                inputJsonSchema: """{"type":"object","properties":{"environment":{"type":"string","default":"production"},"sqlStatement":{"type":"string"}},"required":["sqlStatement"]}""").Value
        };

        foreach (var tool in defaults)
        {
            map[tool.Id] = tool;
        }
    }

    private async Task PersistUnsafeAsync(
        Dictionary<Guid, RegisteredTool> map,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_storageFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var records = map.Values
            .OrderBy(t => t.CreatedAtUtc)
            .Select(t => new StoredToolRecord(
                t.Id,
                t.UniqueName,
                t.DisplayName,
                t.Description,
                t.SourceType.ToString(),
                t.Category.ToString(),
                t.RiskLevel.ToString(),
                t.RequiresApproval,
                t.MaxOutputTokens,
                t.InputJsonSchema,
                t.IsEnabled,
                t.McpServerId,
                t.McpServerName,
                t.RemoteToolName,
                t.TargetAgentId,
                t.CreatedAtUtc,
                t.UpdatedAtUtc))
            .ToList();

        var tempPath = _storageFilePath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, records, SerializerOptions, cancellationToken);
        }

        File.Move(tempPath, _storageFilePath, overwrite: true);
    }

    private sealed record StoredToolRecord(
        Guid Id,
        string UniqueName,
        string DisplayName,
        string? Description,
        string SourceType,
        string Category,
        string RiskLevel,
        bool RequiresApproval,
        int MaxOutputTokens,
        string? InputJsonSchema,
        bool IsEnabled,
        Guid? McpServerId,
        string? McpServerName,
        string? RemoteToolName,
        Guid? TargetAgentId,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset? UpdatedAtUtc);
}
