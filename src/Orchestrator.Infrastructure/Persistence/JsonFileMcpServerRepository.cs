using System.Text.Json;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.McpServers;

namespace Orchestrator.Infrastructure.Persistence;

public sealed class JsonFileMcpServerRepository : IMcpServerRepository
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storageFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, McpServer>? _cache;

    public JsonFileMcpServerRepository(string? storageFilePath = null)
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

            _storageFilePath = Path.Combine(baseDir, "mcp-servers.json");
        }
    }

    public async Task<IReadOnlyList<McpServer>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values
                .OrderByDescending(s => s.UpdatedAtUtc ?? s.CreatedAtUtc)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<McpServer?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map.TryGetValue(id, out var server);
            return server;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ExistsByNameAsync(
        string name,
        Guid? excludeId = null,
        CancellationToken cancellationToken = default)
    {
        var target = name.Trim();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values.Any(s =>
                (!excludeId.HasValue || s.Id != excludeId.Value) &&
                string.Equals(s.Name, target, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddAsync(McpServer server, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map[server.Id] = server;
            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(McpServer server, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map[server.Id] = server;
            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(McpServer server, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            if (map.Remove(server.Id))
            {
                await PersistUnsafeAsync(map, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<Guid, McpServer>> EnsureLoadedUnsafeAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
        {
            return _cache;
        }

        _cache = new Dictionary<Guid, McpServer>();

        if (!File.Exists(_storageFilePath))
        {
            SeedDefaultServers(_cache);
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

            var records = await JsonSerializer.DeserializeAsync<List<StoredMcpServerRecord>>(
                stream,
                SerializerOptions,
                cancellationToken);

            if (records is not null)
            {
                foreach (var r in records)
                {
                    if (r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Name))
                    {
                        continue;
                    }

                    Enum.TryParse<McpTransportType>(r.TransportType, ignoreCase: true, out var transport);
                    Enum.TryParse<McpConnectionStatus>(r.ConnectionStatus, ignoreCase: true, out var status);

                    var server = McpServer.Rehydrate(
                        r.Id,
                        r.Name,
                        r.Description ?? string.Empty,
                        transport,
                        r.IsEnabled,
                        r.Command,
                        r.Arguments,
                        r.EnvironmentVariables,
                        r.EndpointUrl,
                        r.Headers,
                        status,
                        r.LastTestedAtUtc,
                        r.LastSyncedAtUtc,
                        r.LastErrorMessage,
                        r.SyncedToolsCount,
                        r.CreatedAtUtc,
                        r.UpdatedAtUtc);

                    _cache[server.Id] = server;
                }
            }
        }
        catch
        {
            SeedDefaultServers(_cache);
        }

        return _cache;
    }

    private static void SeedDefaultServers(Dictionary<Guid, McpServer> map)
    {
        var fsServer = McpServer.Create(
            name: "Local Workspace Filesystem MCP",
            description: "Built-in/Stdio Model Context Protocol server for inspecting workspace directories, reading code files, and auditing repository structure.",
            transportType: McpTransportType.Stdio,
            isEnabled: true,
            command: "npx",
            arguments: "-y @modelcontextprotocol/server-filesystem .",
            environmentVariables: new Dictionary<string, string>
            {
                ["NODE_NO_WARNINGS"] = "1"
            }).Value;

        var gitHttpServer = McpServer.Create(
            name: "Enterprise DevOps & Git Gateway MCP",
            description: "Streamable HTTP MCP gateway exposing repository search, PR diff analysis, and protected deployment actions.",
            transportType: McpTransportType.StreamableHttp,
            isEnabled: true,
            endpointUrl: "http://localhost:5080/api/v1/mcp-loopback",
            headers: new Dictionary<string, string>
            {
                ["X-MCP-Client"] = "agent-workflow-orchestrator/1.0"
            }).Value;

        map[fsServer.Id] = fsServer;
        map[gitHttpServer.Id] = gitHttpServer;
    }

    private async Task PersistUnsafeAsync(
        Dictionary<Guid, McpServer> map,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_storageFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var records = map.Values
            .OrderBy(s => s.CreatedAtUtc)
            .Select(s => new StoredMcpServerRecord(
                s.Id,
                s.Name,
                s.Description,
                s.TransportType.ToString(),
                s.IsEnabled,
                s.Command,
                s.Arguments,
                s.EnvironmentVariables.ToDictionary(k => k.Key, v => v.Value),
                s.EndpointUrl,
                s.Headers.ToDictionary(k => k.Key, v => v.Value),
                s.ConnectionStatus.ToString(),
                s.LastTestedAtUtc,
                s.LastSyncedAtUtc,
                s.LastErrorMessage,
                s.SyncedToolsCount,
                s.CreatedAtUtc,
                s.UpdatedAtUtc))
            .ToList();

        var tempPath = _storageFilePath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, records, SerializerOptions, cancellationToken);
        }

        File.Move(tempPath, _storageFilePath, overwrite: true);
    }

    private sealed record StoredMcpServerRecord(
        Guid Id,
        string Name,
        string? Description,
        string TransportType,
        bool IsEnabled,
        string? Command,
        string? Arguments,
        Dictionary<string, string>? EnvironmentVariables,
        string? EndpointUrl,
        Dictionary<string, string>? Headers,
        string ConnectionStatus,
        DateTimeOffset? LastTestedAtUtc,
        DateTimeOffset? LastSyncedAtUtc,
        string? LastErrorMessage,
        int SyncedToolsCount,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset? UpdatedAtUtc);
}
