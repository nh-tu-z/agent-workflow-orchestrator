using System.Text.Json;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.Workspaces;

namespace Orchestrator.Infrastructure.Persistence;

public sealed class JsonFileWorkspaceRepository : IWorkspaceRepository
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly StringComparison PathComparison = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;

    private readonly string _storageFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<Guid, Workspace>? _cache;

    public JsonFileWorkspaceRepository(string? storageFilePath = null)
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

            _storageFilePath = Path.Combine(baseDir, "workspaces.json");
        }
    }

    public async Task<IReadOnlyList<Workspace>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values
                .OrderByDescending(w => w.UpdatedAtUtc ?? w.CreatedAtUtc)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Workspace?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map.TryGetValue(id, out var workspace);
            return workspace;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ExistsByFolderPathAsync(
        string normalizedFolderPath,
        Guid? excludeId = null,
        CancellationToken cancellationToken = default)
    {
        var target = Workspace.NormalizeFolderPath(normalizedFolderPath);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            return map.Values.Any(w =>
                (!excludeId.HasValue || w.Id != excludeId.Value) &&
                string.Equals(Workspace.NormalizeFolderPath(w.FolderPath), target, PathComparison));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map[workspace.Id] = workspace;
            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            map[workspace.Id] = workspace;
            await PersistUnsafeAsync(map, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var map = await EnsureLoadedUnsafeAsync(cancellationToken);
            if (map.Remove(workspace.Id))
            {
                await PersistUnsafeAsync(map, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<Guid, Workspace>> EnsureLoadedUnsafeAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
        {
            return _cache;
        }

        _cache = new Dictionary<Guid, Workspace>();

        if (!File.Exists(_storageFilePath))
        {
            return _cache;
        }

        try
        {
            await using var stream = new FileStream(
                _storageFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);

            var records = await JsonSerializer.DeserializeAsync<List<StoredWorkspaceRecord>>(
                stream,
                SerializerOptions,
                cancellationToken);

            if (records is not null)
            {
                foreach (var r in records)
                {
                    if (r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.FolderPath))
                    {
                        continue;
                    }

                    var workspace = Workspace.Rehydrate(
                        r.Id,
                        string.IsNullOrWhiteSpace(r.Name) ? Workspace.ExtractFolderName(r.FolderPath) : r.Name,
                        r.FolderPath,
                        r.Description,
                        r.CreatedAtUtc,
                        r.UpdatedAtUtc,
                        r.LastScannedAtUtc);

                    _cache[workspace.Id] = workspace;
                }
            }
        }
        catch
        {
            // Keep empty cache if file is unreadable or corrupted
        }

        return _cache;
    }

    private async Task PersistUnsafeAsync(
        Dictionary<Guid, Workspace> map,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_storageFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var records = map.Values
            .OrderBy(w => w.CreatedAtUtc)
            .Select(w => new StoredWorkspaceRecord(
                w.Id,
                w.Name,
                w.FolderPath,
                w.Description,
                w.CreatedAtUtc,
                w.UpdatedAtUtc,
                w.LastScannedAtUtc))
            .ToList();

        var tempPath = _storageFilePath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, records, SerializerOptions, cancellationToken);
        }

        File.Move(tempPath, _storageFilePath, overwrite: true);
    }

    private sealed record StoredWorkspaceRecord(
        Guid Id,
        string Name,
        string FolderPath,
        string? Description,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset? UpdatedAtUtc,
        DateTimeOffset? LastScannedAtUtc);
}

