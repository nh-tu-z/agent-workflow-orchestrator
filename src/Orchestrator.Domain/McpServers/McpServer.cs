using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.McpServers;

public enum McpTransportType
{
    Stdio = 0,
    Sse = 1,
    StreamableHttp = 2
}

public enum McpConnectionStatus
{
    Untested = 0,
    Connected = 1,
    Failed = 2
}

public static class McpServerErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("McpServers.NotFound", $"MCP server with ID '{id}' was not found.");

    public static readonly Error DuplicateName =
        Error.Conflict("McpServers.DuplicateName", "An MCP server with the specified name already exists.");

    public static readonly Error NameRequired =
        Error.Validation("McpServers.NameRequired", "MCP server name is required.");

    public static readonly Error StdioCommandRequired =
        Error.Validation("McpServers.StdioCommandRequired", "A process command is required for Stdio MCP transport.");

    public static readonly Error EndpointUrlRequired =
        Error.Validation("McpServers.EndpointUrlRequired", "A valid HTTP/HTTPS endpoint URL is required for SSE or StreamableHttp MCP transport.");
}

public sealed class McpServer : AggregateRoot<Guid>
{
    private readonly Dictionary<string, string> _environmentVariables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    private McpServer()
    {
    }

    private McpServer(
        Guid id,
        string name,
        string description,
        McpTransportType transportType,
        bool isEnabled,
        string? command,
        string? arguments,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? endpointUrl,
        IReadOnlyDictionary<string, string>? headers) : base(id)
    {
        Name = name;
        Description = description;
        TransportType = transportType;
        IsEnabled = isEnabled;
        Command = command;
        Arguments = arguments;
        EndpointUrl = endpointUrl;
        ConnectionStatus = McpConnectionStatus.Untested;

        if (environmentVariables is not null)
        {
            foreach (var kv in environmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    _environmentVariables[kv.Key.Trim()] = kv.Value ?? string.Empty;
                }
            }
        }

        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    _headers[kv.Key.Trim()] = kv.Value ?? string.Empty;
                }
            }
        }
    }

    public string Name { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public McpTransportType TransportType { get; private set; } = McpTransportType.Stdio;
    public bool IsEnabled { get; private set; } = true;

    // Stdio Transport Settings
    public string? Command { get; private set; }
    public string? Arguments { get; private set; }
    public IReadOnlyDictionary<string, string> EnvironmentVariables => _environmentVariables;

    // SSE / StreamableHttp Transport Settings
    public string? EndpointUrl { get; private set; }
    public IReadOnlyDictionary<string, string> Headers => _headers;

    // Connection & Discovery Telemetry
    public McpConnectionStatus ConnectionStatus { get; private set; } = McpConnectionStatus.Untested;
    public DateTimeOffset? LastTestedAtUtc { get; private set; }
    public DateTimeOffset? LastSyncedAtUtc { get; private set; }
    public string? LastErrorMessage { get; private set; }
    public int SyncedToolsCount { get; private set; }

    public static Result<McpServer> Create(
        string name,
        string description,
        McpTransportType transportType,
        bool isEnabled = true,
        string? command = null,
        string? arguments = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        string? endpointUrl = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var validation = ValidateTransportSettings(name, transportType, command, endpointUrl);
        if (validation.IsFailure)
        {
            return Result.Failure<McpServer>(validation.Error);
        }

        var server = new McpServer(
            Guid.NewGuid(),
            name.Trim(),
            description?.Trim() ?? string.Empty,
            transportType,
            isEnabled,
             string.IsNullOrWhiteSpace(command) ? null : command.Trim(),
            string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
            environmentVariables,
            string.IsNullOrWhiteSpace(endpointUrl) ? null : endpointUrl.Trim(),
            headers);

        return Result.Success(server);
    }

    public Result Update(
        string name,
        string description,
        McpTransportType transportType,
        bool isEnabled,
        string? command,
        string? arguments,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? endpointUrl,
        IReadOnlyDictionary<string, string>? headers)
    {
        var validation = ValidateTransportSettings(name, transportType, command, endpointUrl);
        if (validation.IsFailure)
        {
            return validation;
        }

        Name = name.Trim();
        Description = description?.Trim() ?? string.Empty;
        TransportType = transportType;
        IsEnabled = isEnabled;
        Command = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
        Arguments = string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim();
        EndpointUrl = string.IsNullOrWhiteSpace(endpointUrl) ? null : endpointUrl.Trim();

        _environmentVariables.Clear();
        if (environmentVariables is not null)
        {
            foreach (var kv in environmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    _environmentVariables[kv.Key.Trim()] = kv.Value ?? string.Empty;
                }
            }
        }

        _headers.Clear();
        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    _headers[kv.Key.Trim()] = kv.Value ?? string.Empty;
                }
            }
        }

        Touch();
        return Result.Success();
    }

    public void RecordConnectionTest(bool succeeded, string? errorMessage = null)
    {
        ConnectionStatus = succeeded ? McpConnectionStatus.Connected : McpConnectionStatus.Failed;
        LastTestedAtUtc = DateTimeOffset.UtcNow;
        LastErrorMessage = succeeded ? null : errorMessage;
        Touch();
    }

    public void RecordToolSync(int syncedToolsCount)
    {
        ConnectionStatus = McpConnectionStatus.Connected;
        LastSyncedAtUtc = DateTimeOffset.UtcNow;
        LastTestedAtUtc ??= LastSyncedAtUtc;
        LastErrorMessage = null;
        SyncedToolsCount = Math.Max(0, syncedToolsCount);
        Touch();
    }

    public static McpServer Rehydrate(
        Guid id,
        string name,
        string description,
        McpTransportType transportType,
        bool isEnabled,
        string? command,
        string? arguments,
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? endpointUrl,
        IReadOnlyDictionary<string, string>? headers,
        McpConnectionStatus connectionStatus,
        DateTimeOffset? lastTestedAtUtc,
        DateTimeOffset? lastSyncedAtUtc,
        string? lastErrorMessage,
        int syncedToolsCount,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? updatedAtUtc)
    {
        var server = new McpServer(
            id,
            name,
            description,
            transportType,
            isEnabled,
            command,
            arguments,
            environmentVariables,
            endpointUrl,
            headers)
        {
            ConnectionStatus = connectionStatus,
            LastTestedAtUtc = lastTestedAtUtc,
            LastSyncedAtUtc = lastSyncedAtUtc,
            LastErrorMessage = lastErrorMessage,
            SyncedToolsCount = syncedToolsCount,
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = updatedAtUtc
        };

        return server;
    }

    private static Result ValidateTransportSettings(
        string name,
        McpTransportType transportType,
        string? command,
        string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure(McpServerErrors.NameRequired);
        }

        if (transportType == McpTransportType.Stdio)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return Result.Failure(McpServerErrors.StdioCommandRequired);
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(endpointUrl) ||
                !Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Result.Failure(McpServerErrors.EndpointUrlRequired);
            }
        }

        return Result.Success();
    }
}
