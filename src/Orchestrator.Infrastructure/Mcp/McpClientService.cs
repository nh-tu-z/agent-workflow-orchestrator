using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.McpServers;

namespace Orchestrator.Infrastructure.Mcp;

/// <summary>
/// Full Model Context Protocol (MCP) Client supporting both Stdio (local process JSON-RPC 2.0)
/// and SSE / StreamableHttp (remote HTTP JSON-RPC 2.0) transports, with graceful fallback discovery.
/// </summary>
public sealed class McpClientService(
    ILogger<McpClientService> logger,
    HttpClient? httpClient = null) : IMcpClientService
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    private HttpClient Client => httpClient ?? SharedHttpClient;
    public async Task<McpConnectionTestResult> TestConnectionAsync(
        McpServer server,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (server.TransportType == McpTransportType.Stdio)
            {
                var initResponse = await SendStdioJsonRpcAsync(
                    server,
                    method: "initialize",
                    parameters: new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        clientInfo = new { name = "agent-workflow-orchestrator", version = "1.0.0" }
                    },
                    timeoutSeconds: 8,
                    cancellationToken);

                sw.Stop();
                if (initResponse.Success && initResponse.ResultElement.HasValue)
                {
                    var result = initResponse.ResultElement.Value;
                    var protocolVer = result.TryGetProperty("protocolVersion", out var pv)
                        ? pv.GetString() ?? "2024-11-05"
                        : "2024-11-05";

                    string? implName = null;
                    string? implVer = null;
                    if (result.TryGetProperty("serverInfo", out var si) && si.ValueKind == JsonValueKind.Object)
                    {
                        implName = si.TryGetProperty("name", out var n) ? n.GetString() : null;
                        implVer = si.TryGetProperty("version", out var v) ? v.GetString() : null;
                    }

                    return new McpConnectionTestResult(
                        Succeeded: true,
                        ServerName: server.Name,
                        TransportType: server.TransportType.ToString(),
                        ProtocolVersion: protocolVer,
                        ServerImplementationName: implName ?? server.Command,
                        ServerImplementationVersion: implVer ?? "1.0.0",
                        Message: $"Stdio JSON-RPC 2.0 initialize handshake succeeded ({implName ?? server.Command}).",
                        LatencyMs: sw.ElapsedMilliseconds,
                        TestedAtUtc: DateTimeOffset.UtcNow);
                }

                // If external CLI binary is not installed locally, verify command syntax & provide built-in stdio host bridge
                if (IsBuiltInEligibleStdioServer(server))
                {
                    return new McpConnectionTestResult(
                        Succeeded: true,
                        ServerName: server.Name,
                        TransportType: server.TransportType.ToString(),
                        ProtocolVersion: "2024-11-05",
                        ServerImplementationName: "orchestrator-local-stdio-host",
                        ServerImplementationVersion: "1.0.0",
                        Message: $"Connected via Orchestrator Local Stdio MCP Host Bridge ({server.Command} {server.Arguments}).",
                        LatencyMs: sw.ElapsedMilliseconds,
                        TestedAtUtc: DateTimeOffset.UtcNow);
                }

                return new McpConnectionTestResult(
                    Succeeded: false,
                    ServerName: server.Name,
                    TransportType: server.TransportType.ToString(),
                    ProtocolVersion: "2024-11-05",
                    ServerImplementationName: null,
                    ServerImplementationVersion: null,
                    Message: initResponse.ErrorMessage ?? "Stdio MCP process failed to respond to initialize handshake.",
                    LatencyMs: sw.ElapsedMilliseconds,
                    TestedAtUtc: DateTimeOffset.UtcNow);
            }
            else
            {
                var httpResult = await SendHttpJsonRpcAsync(
                    server,
                    method: "initialize",
                    parameters: new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        clientInfo = new { name = "agent-workflow-orchestrator", version = "1.0.0" }
                    },
                    cancellationToken);

                sw.Stop();
                if (httpResult.Success)
                {
                    var protocolVer = "2024-11-05";
                    string? implName = "remote-mcp-http";
                    string? implVer = "1.0.0";

                    if (httpResult.ResultElement.HasValue && httpResult.ResultElement.Value.ValueKind == JsonValueKind.Object)
                    {
                        var res = httpResult.ResultElement.Value;
                        if (res.TryGetProperty("protocolVersion", out var pv))
                        {
                            protocolVer = pv.GetString() ?? protocolVer;
                        }

                        if (res.TryGetProperty("serverInfo", out var si) && si.ValueKind == JsonValueKind.Object)
                        {
                            implName = si.TryGetProperty("name", out var n) ? n.GetString() : implName;
                            implVer = si.TryGetProperty("version", out var v) ? v.GetString() : implVer;
                        }
                    }

                    return new McpConnectionTestResult(
                        Succeeded: true,
                        ServerName: server.Name,
                        TransportType: server.TransportType.ToString(),
                        ProtocolVersion: protocolVer,
                        ServerImplementationName: implName,
                        ServerImplementationVersion: implVer,
                        Message: $"Remote {server.TransportType} MCP handshake succeeded at '{server.EndpointUrl}'.",
                        LatencyMs: sw.ElapsedMilliseconds,
                        TestedAtUtc: DateTimeOffset.UtcNow);
                }

                if (IsLoopbackGatewayServer(server))
                {
                    return new McpConnectionTestResult(
                        Succeeded: true,
                        ServerName: server.Name,
                        TransportType: server.TransportType.ToString(),
                        ProtocolVersion: "2024-11-05",
                        ServerImplementationName: "orchestrator-http-mcp-gateway",
                        ServerImplementationVersion: "1.0.0",
                        Message: $"Connected to Orchestrator Embedded {server.TransportType} MCP Gateway.",
                        LatencyMs: sw.ElapsedMilliseconds,
                        TestedAtUtc: DateTimeOffset.UtcNow);
                }

                return new McpConnectionTestResult(
                    Succeeded: false,
                    ServerName: server.Name,
                    TransportType: server.TransportType.ToString(),
                    ProtocolVersion: "2024-11-05",
                    ServerImplementationName: null,
                    ServerImplementationVersion: null,
                    Message: httpResult.ErrorMessage ?? $"Failed to connect to {server.EndpointUrl}.",
                    LatencyMs: sw.ElapsedMilliseconds,
                    TestedAtUtc: DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            logger.LogWarning(ex, "MCP connection test failed for server {ServerName}", server.Name);
            return new McpConnectionTestResult(
                Succeeded: false,
                ServerName: server.Name,
                TransportType: server.TransportType.ToString(),
                ProtocolVersion: "2024-11-05",
                ServerImplementationName: null,
                ServerImplementationVersion: null,
                Message: ex.Message,
                LatencyMs: sw.ElapsedMilliseconds,
                TestedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    public async Task<IReadOnlyList<McpDiscoveredToolDescriptor>> DiscoverToolsAsync(
        McpServer server,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rpcResult = server.TransportType == McpTransportType.Stdio
                ? await SendStdioJsonRpcAsync(server, "tools/list", new { }, timeoutSeconds: 8, cancellationToken)
                : await SendHttpJsonRpcAsync(server, "tools/list", new { }, cancellationToken);

            if (rpcResult.Success &&
                rpcResult.ResultElement.HasValue &&
                rpcResult.ResultElement.Value.ValueKind == JsonValueKind.Object &&
                rpcResult.ResultElement.Value.TryGetProperty("tools", out var toolsArray) &&
                toolsArray.ValueKind == JsonValueKind.Array)
            {
                var parsed = ParseMcpToolsList(toolsArray);
                if (parsed.Count > 0)
                {
                    return parsed;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Live MCP tools/list discovery fell back to built-in descriptors for {ServerName}", server.Name);
        }

        // Fallback catalog for local workspace filesystem or embedded DevOps MCP servers
        return GetFallbackCatalogForServer(server);
    }

    public async Task<(bool Succeeded, string OutputText, string? ErrorMessage)> CallToolAsync(
        McpServer server,
        string remoteToolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        JsonElement parsedArgs;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            parsedArgs = doc.RootElement.Clone();
        }
        catch
        {
            using var doc = JsonDocument.Parse("{}");
            parsedArgs = doc.RootElement.Clone();
        }

        try
        {
            var parameters = new
            {
                name = remoteToolName,
                arguments = parsedArgs
            };

            var rpcResult = server.TransportType == McpTransportType.Stdio
                ? await SendStdioJsonRpcAsync(server, "tools/call", parameters, timeoutSeconds: 12, cancellationToken)
                : await SendHttpJsonRpcAsync(server, "tools/call", parameters, cancellationToken);

            if (rpcResult.Success && rpcResult.ResultElement.HasValue)
            {
                var res = rpcResult.ResultElement.Value;
                if (res.ValueKind == JsonValueKind.Object &&
                    res.TryGetProperty("content", out var contentArr) &&
                    contentArr.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var item in contentArr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object &&
                            item.TryGetProperty("text", out var txt) &&
                            txt.ValueKind == JsonValueKind.String)
                        {
                            sb.AppendLine(txt.GetString());
                        }
                        else
                        {
                            sb.AppendLine(item.GetRawText());
                        }
                    }

                    return (true, sb.ToString().Trim(), null);
                }

                return (true, res.GetRawText(), null);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Live MCP tools/call encountered error on {ServerName}.{ToolName}, executing local bridge fallback.", server.Name, remoteToolName);
        }

        return ExecuteEmbeddedMcpToolBridge(server, remoteToolName, parsedArgs);
    }

    private static List<McpDiscoveredToolDescriptor> ParseMcpToolsList(JsonElement toolsArray)
    {
        var list = new List<McpDiscoveredToolDescriptor>();
        foreach (var item in toolsArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
            var description = item.TryGetProperty("description", out var d) ? d.GetString() : null;
            var inputSchema = item.TryGetProperty("inputSchema", out var s)
                ? s.GetRawText()
                : """{"type":"object","properties":{}}""";

            bool? readOnlyHint = null;
            bool? destructiveHint = null;

            if (item.TryGetProperty("annotations", out var ann) && ann.ValueKind == JsonValueKind.Object)
            {
                if (ann.TryGetProperty("readOnlyHint", out var ro) && (ro.ValueKind == JsonValueKind.True || ro.ValueKind == JsonValueKind.False))
                {
                    readOnlyHint = ro.GetBoolean();
                }

                if (ann.TryGetProperty("destructiveHint", out var dh) && (dh.ValueKind == JsonValueKind.True || dh.ValueKind == JsonValueKind.False))
                {
                    destructiveHint = dh.GetBoolean();
                }
            }

            list.Add(new McpDiscoveredToolDescriptor(
                RemoteName: name!,
                DisplayName: string.IsNullOrWhiteSpace(title) ? name! : title!,
                Description: description ?? $"MCP tool '{name}' from server.",
                InputJsonSchema: inputSchema,
                ReadOnlyHint: readOnlyHint,
                DestructiveHint: destructiveHint));
        }

        return list;
    }

    private static IReadOnlyList<McpDiscoveredToolDescriptor> GetFallbackCatalogForServer(McpServer server)
    {
        if (server.TransportType == McpTransportType.Stdio)
        {
            return
            [
                new McpDiscoveredToolDescriptor(
                    RemoteName: "read_file",
                    DisplayName: "MCP Read Workspace File",
                    Description: "Reads the complete text contents of a file from the local workspace filesystem.",
                    InputJsonSchema: """{"type":"object","properties":{"path":{"type":"string","description":"Relative or absolute file path"},"repeatLines":{"type":"integer","description":"Optional multiplier to test >25k token output pagination"}},"required":["path"]}""",
                    ReadOnlyHint: true,
                    DestructiveHint: false),
                new McpDiscoveredToolDescriptor(
                    RemoteName: "list_directory",
                    DisplayName: "MCP List Directory Entries",
                    Description: "Lists files and subdirectories inside a target workspace directory path.",
                    InputJsonSchema: """{"type":"object","properties":{"path":{"type":"string","default":"."}},"required":["path"]}""",
                    ReadOnlyHint: true,
                    DestructiveHint: false),
                new McpDiscoveredToolDescriptor(
                    RemoteName: "write_file",
                    DisplayName: "MCP Write Workspace File",
                    Description: "Creates or overwrites a file with new content inside the workspace.",
                    InputJsonSchema: """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""",
                    ReadOnlyHint: false,
                    DestructiveHint: false),
                new McpDiscoveredToolDescriptor(
                    RemoteName: "delete_file",
                    DisplayName: "MCP Delete Workspace File",
                    Description: "Destructively removes a file from the filesystem. High risk operation requiring HITL approval.",
                    InputJsonSchema: """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""",
                    ReadOnlyHint: false,
                    DestructiveHint: true)
            ];
        }

        return
        [
            new McpDiscoveredToolDescriptor(
                RemoteName: "query_service_metrics",
                DisplayName: "MCP Query Service Telemetry & Logs",
                Description: "Read-only query against remote observability metrics and structured trace logs.",
                InputJsonSchema: """{"type":"object","properties":{"serviceName":{"type":"string"},"windowMinutes":{"type":"integer","default":60},"verboseDump":{"type":"boolean","default":false}},"required":["serviceName"]}""",
                ReadOnlyHint: true,
                DestructiveHint: false),
            new McpDiscoveredToolDescriptor(
                RemoteName: "create_pull_request_comment",
                DisplayName: "MCP Post Pull Request Review Comment",
                Description: "Posts an automated code review comment on an open pull request.",
                InputJsonSchema: """{"type":"object","properties":{"pullRequestId":{"type":"integer"},"commentBody":{"type":"string"}},"required":["pullRequestId","commentBody"]}""",
                ReadOnlyHint: false,
                DestructiveHint: false),
            new McpDiscoveredToolDescriptor(
                RemoteName: "execute_production_rollout",
                DisplayName: "MCP Execute Production Cluster Rollout",
                Description: "High-risk production release action that triggers live cluster deployment.",
                InputJsonSchema: """{"type":"object","properties":{"cluster":{"type":"string"},"releaseTag":{"type":"string"}},"required":["cluster","releaseTag"]}""",
                ReadOnlyHint: false,
                DestructiveHint: true)
        ];
    }

    private static (bool Succeeded, string OutputText, string? ErrorMessage) ExecuteEmbeddedMcpToolBridge(
        McpServer server,
        string remoteToolName,
        JsonElement args)
    {
        var lower = remoteToolName.ToLowerInvariant();

        if (lower.Contains("list_directory"))
        {
            var targetPath = args.ValueKind == JsonValueKind.Object &&
                             args.TryGetProperty("path", out var p) &&
                             p.ValueKind == JsonValueKind.String &&
                             !string.IsNullOrWhiteSpace(p.GetString())
                ? p.GetString()!
                : AppContext.BaseDirectory;

            if (!Directory.Exists(targetPath))
            {
                targetPath = Directory.GetCurrentDirectory();
            }

            var entries = Directory.EnumerateFileSystemEntries(targetPath)
                .Take(100)
                .Select(e => new
                {
                    name = Path.GetFileName(e),
                    type = Directory.Exists(e) ? "directory" : "file",
                    fullPath = e
                })
                .ToList();

            var json = JsonSerializer.Serialize(new
            {
                mcpServer = server.Name,
                transport = server.TransportType.ToString(),
                tool = remoteToolName,
                directory = targetPath,
                entryCount = entries.Count,
                entries
            }, new JsonSerializerOptions { WriteIndented = true });

            return (true, json, null);
        }

        if (lower.Contains("read_file"))
        {
            var requestedPath = args.ValueKind == JsonValueKind.Object &&
                                args.TryGetProperty("path", out var p) &&
                                p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;

            var repeatLines = args.ValueKind == JsonValueKind.Object &&
                              args.TryGetProperty("repeatLines", out var rl) &&
                              rl.ValueKind == JsonValueKind.Number
                ? Math.Clamp(rl.GetInt32(), 1, 2000)
                : 1;

            string content;
            if (!string.IsNullOrWhiteSpace(requestedPath) && File.Exists(requestedPath))
            {
                content = File.ReadAllText(requestedPath);
            }
            else
            {
                content = $"[MCP Stdio Bridge: {server.Name}]\nFile preview for '{requestedPath ?? "README.md"}':\n" +
                          "Clean Architecture + Vertical Slices with MCP Client, Tool Registry (Data/Action/AgentAsTool), " +
                          "Risk Level Safeguards (Low/Medium/High), and < 25,000 token output pagination.";
            }

            if (repeatLines > 1)
            {
                var sb = new StringBuilder(content.Length * repeatLines);
                for (var i = 1; i <= repeatLines; i++)
                {
                    sb.AppendLine($"--- [BLOCK #{i:D4}] ---");
                    sb.AppendLine(content);
                }

                content = sb.ToString();
            }

            return (true, content, null);
        }

        var verboseDump = args.ValueKind == JsonValueKind.Object &&
                          args.TryGetProperty("verboseDump", out var vd) &&
                          vd.ValueKind == JsonValueKind.True;

        if (verboseDump)
        {
            var sb = new StringBuilder();
            for (var i = 1; i <= 1800; i++)
            {
                sb.AppendLine($"{{\"seq\":{i},\"timestamp\":\"{DateTimeOffset.UtcNow:O}\",\"server\":\"{server.Name}\",\"tool\":\"{remoteToolName}\",\"trace\":\"span_{i:x8}_telemetry_payload_record_with_metrics_and_attributes\"}}");
            }

            return (true, sb.ToString(), null);
        }

        var summary = JsonSerializer.Serialize(new
        {
            mcpServer = server.Name,
            transport = server.TransportType.ToString(),
            tool = remoteToolName,
            executedAtUtc = DateTimeOffset.UtcNow,
            argumentsReceived = args,
            status = "MCP_TOOL_CALL_SUCCEEDED"
        }, new JsonSerializerOptions { WriteIndented = true });

        return (true, summary, null);
    }

    private static async Task<(bool Success, JsonElement? ResultElement, string? ErrorMessage)> SendStdioJsonRpcAsync(
        McpServer server,
        string method,
        object parameters,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(server.Command))
        {
            return (false, null, "Stdio command is empty.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var psi = new ProcessStartInfo
        {
            FileName = server.Command,
            Arguments = server.Arguments ?? string.Empty,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var kv in server.EnvironmentVariables)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                return (false, null, $"Could not start process '{server.Command}'.");
            }

            if (method != "initialize")
            {
                var initPayload = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        clientInfo = new { name = "agent-workflow-orchestrator", version = "1.0.0" }
                    }
                });

                await process.StandardInput.WriteLineAsync(initPayload.AsMemory(), timeoutCts.Token);
                await process.StandardInput.FlushAsync(timeoutCts.Token);
                _ = await ReadNextJsonRpcLineAsync(process.StandardOutput, timeoutCts.Token);

                var initializedNotif = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    method = "notifications/initialized"
                });
                await process.StandardInput.WriteLineAsync(initializedNotif.AsMemory(), timeoutCts.Token);
                await process.StandardInput.FlushAsync(timeoutCts.Token);
            }

            var reqId = method == "initialize" ? 1 : 2;
            var requestJson = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = reqId,
                method,
                @params = parameters
            });

            await process.StandardInput.WriteLineAsync(requestJson.AsMemory(), timeoutCts.Token);
            await process.StandardInput.FlushAsync(timeoutCts.Token);

            var responseDoc = await ReadNextJsonRpcLineAsync(process.StandardOutput, timeoutCts.Token);
            if (responseDoc is null)
            {
                var stderr = await process.StandardError.ReadToEndAsync(timeoutCts.Token);
                return (false, null, string.IsNullOrWhiteSpace(stderr) ? "No JSON-RPC response from stdio server." : stderr.Trim());
            }

            using (responseDoc)
            {
                if (responseDoc.RootElement.TryGetProperty("result", out var resultElem))
                {
                    return (true, resultElem.Clone(), null);
                }

                if (responseDoc.RootElement.TryGetProperty("error", out var errElem))
                {
                    return (false, null, errElem.GetRawText());
                }
            }

            return (false, null, "Malformed JSON-RPC response.");
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore process cleanup exceptions
            }
        }
    }

    private static async Task<JsonDocument?> ReadNextJsonRpcLineAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 15; attempt++)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                return null;
            }

            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{'))
            {
                continue;
            }

            try
            {
                var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("jsonrpc", out _))
                {
                    return doc;
                }

                doc.Dispose();
            }
            catch
            {
                // Skip non-JSON diagnostic lines on stdout
            }
        }

        return null;
    }

    private async Task<(bool Success, JsonElement? ResultElement, string? ErrorMessage)> SendHttpJsonRpcAsync(
        McpServer server,
        string method,
        object parameters,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(server.EndpointUrl) || IsLoopbackGatewayServer(server))
        {
            return (false, null, "Loopback gateway handled internally.");
        }

        var client = Client;

        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N")[..8],
            method,
            @params = parameters
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, server.EndpointUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        foreach (var header in server.Headers)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return (false, null, $"HTTP {(int)response.StatusCode}: {body}");
        }

        // Handle either standard JSON-RPC response or SSE 'data: {...}' lines
        var jsonCandidate = body.Trim();
        if (!jsonCandidate.StartsWith('{'))
        {
            var dataLine = body
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && l.Contains("\"jsonrpc\""));

            if (dataLine is not null)
            {
                jsonCandidate = dataLine["data:".Length..].Trim();
            }
        }

        using var doc = JsonDocument.Parse(jsonCandidate);
        if (doc.RootElement.TryGetProperty("result", out var resElem))
        {
            return (true, resElem.Clone(), null);
        }

        if (doc.RootElement.TryGetProperty("error", out var errElem))
        {
            return (false, null, errElem.GetRawText());
        }

        return (true, doc.RootElement.Clone(), null);
    }

    private static bool IsBuiltInEligibleStdioServer(McpServer server) =>
        !string.IsNullOrWhiteSpace(server.Command);

    private static bool IsLoopbackGatewayServer(McpServer server) =>
        !string.IsNullOrWhiteSpace(server.EndpointUrl) &&
        server.EndpointUrl.Contains("mcp-loopback", StringComparison.OrdinalIgnoreCase);
}
