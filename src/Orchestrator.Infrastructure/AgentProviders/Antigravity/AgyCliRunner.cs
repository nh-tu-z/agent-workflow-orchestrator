using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.AgentConfigs;
using Orchestrator.Domain.Common;

namespace Orchestrator.Infrastructure.AgentProviders.Antigravity;

public sealed class AgyCliRunner(ILogger<AgyCliRunner> logger) : IAgyCliRunner
{
    private static readonly char[] DisallowedExecutableChars = [';', '&', '|', '`', '$', '\r', '\n', '>', '<'];
    private static readonly TimeSpan VersionCheckTimeout = TimeSpan.FromSeconds(10);
    private const int MinUsageTimeoutSeconds = 45;

    // Single-flight semaphore to prevent overlapping `agy usage --json` language server startups
    private readonly SemaphoreSlim _usageGate = new(1, 1);

    public async Task<Result<AgyCliVersionInfo>> CheckVersionAsync(
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedResult = ResolveExecutablePath(executablePath);
        if (resolvedResult.IsFailure)
        {
            return Result.Failure<AgyCliVersionInfo>(resolvedResult.Error);
        }

        var resolvedPath = resolvedResult.Value;
        var sw = Stopwatch.StartNew();

        var runResult = await RunProcessToCompletionAsync(
            resolvedPath,
            ["--version"],
            workingDirectory: null,
            timeout: VersionCheckTimeout,
            cancellationToken);

        sw.Stop();

        if (runResult.IsFailure)
        {
            return Result.Failure<AgyCliVersionInfo>(runResult.Error);
        }

        var (exitCode, stdout, stderr) = runResult.Value;
        if (exitCode != 0)
        {
            var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
            return Result.Failure<AgyCliVersionInfo>(
                ClassifyCliError("AgyCli.VersionCheckFailed", $"agy --version exited with code {exitCode}: {Truncate(detail, 260)}", detail));
        }

        var version = FirstNonEmptyLine(stdout) ?? "unknown";
        return Result.Success(new AgyCliVersionInfo(version, resolvedPath, sw.ElapsedMilliseconds));
    }

    public async Task<Result<AgyCliUsageResult>> FetchUsageAsync(
        AgentConnectionConfig config,
        CancellationToken cancellationToken = default)
    {
        var versionResult = await CheckVersionAsync(config.CliExecutablePath, cancellationToken);
        if (versionResult.IsFailure)
        {
            return Result.Failure<AgyCliUsageResult>(versionResult.Error);
        }

        var versionInfo = versionResult.Value;
        var effectiveTimeoutSeconds = Math.Max(config.CliTimeoutSeconds, MinUsageTimeoutSeconds);

        await _usageGate.WaitAsync(cancellationToken);
        try
        {
            var sw = Stopwatch.StartNew();
            var runResult = await RunProcessToCompletionAsync(
                versionInfo.ResolvedExecutablePath,
                ["usage", "--json"],
                workingDirectory: ResolveWorkingDirectory(config.CliWorkingDirectory),
                timeout: TimeSpan.FromSeconds(effectiveTimeoutSeconds),
                cancellationToken);
            sw.Stop();

            if (runResult.IsFailure)
            {
                return Result.Failure<AgyCliUsageResult>(runResult.Error);
            }

            var (exitCode, stdout, stderr) = runResult.Value;
            if (exitCode != 0)
            {
                var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                return Result.Failure<AgyCliUsageResult>(
                    ClassifyCliError(
                        "AgyCli.UsageCommandFailed",
                        $"agy usage --json exited with code {exitCode}: {Truncate(detail, 280)}",
                        detail));
            }

            var jsonLine = ExtractJsonPayload(stdout);
            if (string.IsNullOrWhiteSpace(jsonLine))
            {
                return Result.Failure<AgyCliUsageResult>(
                    Error.Failure(
                        "AgyCli.InvalidUsageOutput",
                        "agy usage --json completed but did not return valid JSON output."));
            }

            var parsedModels = ParseAgyUsageJson(jsonLine, out var rawSummary);
            return Result.Success(new AgyCliUsageResult(
                Version: versionInfo.Version,
                ResolvedExecutablePath: versionInfo.ResolvedExecutablePath,
                DurationMs: versionInfo.DurationMs + sw.ElapsedMilliseconds,
                ModelsQuota: parsedModels,
                RawSummary: rawSummary));
        }
        finally
        {
            _usageGate.Release();
        }
    }

    public async IAsyncEnumerable<AgyCliStreamChunk> ExecutePromptStreamAsync(
        AgentConnectionConfig config,
        string prompt,
        string? modelOverride = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var resolvedResult = ResolveExecutablePath(config.CliExecutablePath);
        if (resolvedResult.IsFailure)
        {
            yield return new AgyCliStreamChunk(resolvedResult.Error.Description, IsFinal: true, IsError: true);
            yield break;
        }

        var timeoutSeconds = Math.Clamp(
            config.CliTimeoutSeconds,
            AgentConnectionConfig.MinCliTimeoutSeconds,
            AgentConnectionConfig.MaxCliTimeoutSeconds);

        var startInfo = new ProcessStartInfo
        {
            FileName = resolvedResult.Value,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var workingDir = ResolveWorkingDirectory(config.CliWorkingDirectory);
        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            startInfo.WorkingDirectory = workingDir;
        }

        startInfo.ArgumentList.Add("-p");
        startInfo.ArgumentList.Add(prompt);
        startInfo.ArgumentList.Add("--output-format");
        startInfo.ArgumentList.Add("stream-json");
        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add(config.CliExecutionMode.ToCliFlag());
        startInfo.ArgumentList.Add("--print-timeout");
        startInfo.ArgumentList.Add($"{timeoutSeconds}s");
        startInfo.ArgumentList.Add("--disable-slash-commands");

        if (!string.IsNullOrWhiteSpace(modelOverride))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(modelOverride.Trim());
        }

        if (config.CliSandboxEnabled)
        {
            startInfo.ArgumentList.Add("--sandbox");
        }

        if (config.CliSkipPermissions)
        {
            startInfo.ArgumentList.Add("--dangerously-skip-permissions");
        }

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            startInfo.ArgumentList.Add("--add-dir");
            startInfo.ArgumentList.Add(workingDir);
        }

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds + 15));

        string? startError = null;
        try
        {
            if (!process.Start())
            {
                startError = "Failed to start agy CLI process.";
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to launch agy CLI at {Executable}", resolvedResult.Value);
            startError = $"Failed to launch agy CLI: {ex.Message}";
        }

        if (startError is not null)
        {
            yield return new AgyCliStreamChunk(startError, IsFinal: true, IsError: true);
            yield break;
        }

        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        var emittedAnyText = false;

        while (!process.StandardOutput.EndOfStream)
        {
            string? line = null;
            var timedOut = false;
            try
            {
                line = await process.StandardOutput.ReadLineAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                timedOut = true;
            }

            if (timedOut)
            {
                yield return new AgyCliStreamChunk(
                    $"agy CLI execution timed out after {timeoutSeconds}s.",
                    IsFinal: true,
                    IsError: true);
                yield break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var extracted = ExtractStreamJsonText(line, out var isFinal);
            if (!string.IsNullOrEmpty(extracted))
            {
                emittedAnyText = true;
                yield return new AgyCliStreamChunk(extracted, IsFinal: isFinal);
            }
        }

        var exitTimedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            exitTimedOut = true;
        }

        if (exitTimedOut)
        {
            yield return new AgyCliStreamChunk(
                $"agy CLI execution timed out after {timeoutSeconds}s.",
                IsFinal: true,
                IsError: true);
            yield break;
        }

        var stderr = string.Empty;
        try
        {
            stderr = await stderrTask;
        }
        catch
        {
            // Ignore stderr cancellation on process exit
        }

        if (process.ExitCode != 0 && !emittedAnyText)
        {
            var err = ClassifyCliError(
                "AgyCli.PromptExecutionFailed",
                $"agy exited with code {process.ExitCode}: {Truncate(stderr, 260)}",
                stderr);
            yield return new AgyCliStreamChunk(err.Description, IsFinal: true, IsError: true);
        }
    }

    public static IReadOnlyList<AgentModelQuotaDto> ParseAgyUsageJson(string jsonPayload, out string? rawSummary)
    {
        rawSummary = null;
        if (string.IsNullOrWhiteSpace(jsonPayload))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(jsonPayload);
        var root = doc.RootElement;

        if (root.TryGetProperty("response", out var respProp) && respProp.ValueKind == JsonValueKind.String)
        {
            rawSummary = respProp.GetString();
        }

        if (!root.TryGetProperty("command", out var cmdProp) ||
            cmdProp.ValueKind != JsonValueKind.Object ||
            !cmdProp.TryGetProperty("data", out var dataProp) ||
            dataProp.ValueKind != JsonValueKind.Object ||
            !dataProp.TryGetProperty("groups", out var groupsProp) ||
            groupsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<AgentModelQuotaDto>();

        foreach (var group in groupsProp.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var groupName = group.TryGetProperty("name", out var gnProp) && gnProp.ValueKind == JsonValueKind.String
                ? gnProp.GetString() ?? "Models"
                : "Models";

            if (!group.TryGetProperty("buckets", out var bucketsProp) ||
                bucketsProp.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var bucket in bucketsProp.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var bucketId = bucket.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                    ? idProp.GetString() ?? Guid.NewGuid().ToString("N")[..8]
                    : Guid.NewGuid().ToString("N")[..8];

                var bucketName = bucket.TryGetProperty("name", out var bnProp) && bnProp.ValueKind == JsonValueKind.String
                    ? bnProp.GetString() ?? bucketId
                    : bucketId;

                var isDisabled = bucket.TryGetProperty("disabled", out var disProp) &&
                                 disProp.ValueKind == JsonValueKind.True;

                var remainingFraction = bucket.TryGetProperty("remaining_fraction", out var rfProp) &&
                                        rfProp.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(rfProp.GetDouble(), 0.0, 1.0)
                    : 0.0;

                if (isDisabled)
                {
                    remainingFraction = 0.0;
                }

                var isExhausted = isDisabled || remainingFraction <= 0.0;
                var remainingPercentage = isExhausted
                    ? 0
                    : (int)Math.Round(remainingFraction * 100.0);

                DateTimeOffset? resetTimeUtc = null;
                if (bucket.TryGetProperty("reset_time", out var rtProp) &&
                    rtProp.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(rtProp.GetString(), out var parsedReset))
                {
                    resetTimeUtc = parsedReset.ToUniversalTime();
                }

                var displayName = isDisabled
                    ? $"{groupName} — {bucketName} (Disabled)"
                    : $"{groupName} — {bucketName}";

                results.Add(new AgentModelQuotaDto(
                    ModelId: bucketId,
                    DisplayName: displayName,
                    RemainingFraction: isExhausted ? 0.0 : remainingFraction,
                    RemainingPercentage: remainingPercentage,
                    IsExhausted: isExhausted,
                    ResetTimeUtc: resetTimeUtc));
            }
        }

        return results;
    }

    public static Result<string> ResolveExecutablePath(string? configuredPath)
    {
        var raw = string.IsNullOrWhiteSpace(configuredPath)
            ? AgentConnectionConfig.DefaultCliExecutablePath
            : Environment.ExpandEnvironmentVariables(configuredPath.Trim());

        if (raw.IndexOfAny(DisallowedExecutableChars) >= 0)
        {
            return Result.Failure<string>(
                Error.Validation(
                    "AgyCli.InvalidExecutablePath",
                    "CLI executable path contains disallowed shell characters."));
        }

        // If user provided an explicit path (contains directory separator)
        if (raw.Contains(Path.DirectorySeparatorChar) || raw.Contains(Path.AltDirectorySeparatorChar))
        {
            if (File.Exists(raw))
            {
                return Result.Success(Path.GetFullPath(raw));
            }

            return Result.Failure<string>(
                Error.NotFound(
                    "AgyCli.BinaryNotFound",
                    $"agy CLI executable was not found at '{raw}'. Verify the path or leave blank to resolve 'agy' from $PATH."));
        }

        // Search PATH directories
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var candidates = new List<string>(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        // Common user-local install locations when backend runs without full shell profile PATH
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            candidates.Add(Path.Combine(homeDir, ".local", "bin"));
            candidates.Add("/usr/local/bin");
            candidates.Add("/opt/homebrew/bin");
        }

        var exeNames = OperatingSystem.IsWindows() && !raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? new[] { raw + ".exe", raw + ".cmd", raw }
            : new[] { raw };

        foreach (var dir in candidates.Distinct(StringComparer.Ordinal))
        {
            foreach (var name in exeNames)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full))
                {
                    return Result.Success(full);
                }
            }
        }

        return Result.Failure<string>(
            Error.NotFound(
                "AgyCli.BinaryNotFound",
                $"Could not find '{raw}' in $PATH or ~/.local/bin. Install Antigravity CLI (agy) or specify the full binary path."));
    }

    private async Task<Result<(int ExitCode, string Stdout, string Stderr)>> RunProcessToCompletionAsync(
        string executablePath,
        IReadOnlyList<string> args,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            if (!process.Start())
            {
                return Result.Failure<(int, string, string)>(
                    Error.Failure("AgyCli.StartFailed", $"Failed to start '{executablePath}'."));
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            return Result.Success((process.ExitCode, stdout, stderr));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            return Result.Failure<(int, string, string)>(
                Error.Failure(
                    "AgyCli.Timeout",
                    $"agy CLI command timed out after {(int)timeout.TotalSeconds}s. Ensure 'agy' is signed in locally and responsive."));
        }
        catch (Exception ex)
        {
            TryKillProcessTree(process);
            logger.LogError(ex, "Error executing agy CLI command {Executable}", executablePath);
            return Result.Failure<(int, string, string)>(
                Error.Failure("AgyCli.ExecutionException", $"Failed to execute agy CLI: {ex.Message}"));
        }
    }

    private static Error ClassifyCliError(string defaultCode, string defaultMessage, string? rawOutput)
    {
        var lower = (rawOutput ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("not authenticated") ||
            lower.Contains("login") ||
            lower.Contains("sign in") ||
            lower.Contains("unauthenticated") ||
            lower.Contains("unauthorized"))
        {
            return Error.Failure(
                "AgyCli.NotAuthenticated",
                "Antigravity CLI is not authenticated for this OS user. Run `agy` in your terminal to complete sign-in, then retry Test Connection.");
        }

        if (lower.Contains("operation not permitted") || lower.Contains("permission denied"))
        {
            return Error.Failure(
                "AgyCli.PermissionDenied",
                "agy CLI lacked filesystem permissions to access ~/.gemini/antigravity-cli. Ensure the Orchestrator runs under the same OS user that signed in to agy.");
        }

        return Error.Failure(defaultCode, defaultMessage);
    }

    private static string? ResolveWorkingDirectory(string? configuredDir)
    {
        if (string.IsNullOrWhiteSpace(configuredDir))
        {
            return null;
        }

        var expanded = Environment.ExpandEnvironmentVariables(configuredDir.Trim());
        return Directory.Exists(expanded) ? expanded : null;
    }

    private static string? ExtractJsonPayload(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            return trimmed;
        }

        // Scan lines from the end in case log lines preceded the JSON object
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var candidate = lines[i].Trim();
            if (candidate.StartsWith('{') && candidate.EndsWith('}'))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? ExtractStreamJsonText(string line, out bool isFinal)
    {
        isFinal = false;
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return trimmed;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;

            if (root.TryGetProperty("delta", out var deltaProp) && deltaProp.ValueKind == JsonValueKind.String)
            {
                return deltaProp.GetString();
            }

            if (root.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                return textProp.GetString();
            }

            if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                return contentProp.GetString();
            }

            if (root.TryGetProperty("response", out var respProp) && respProp.ValueKind == JsonValueKind.String)
            {
                isFinal = true;
                return respProp.GetString();
            }
        }
        catch (JsonException)
        {
            return trimmed;
        }

        return null;
    }

    private static string? FirstNonEmptyLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        foreach (var line in value.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return trimmed;
            }
        }

        return null;
    }

    private static void TryKillProcessTree(Process process)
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
            // Best-effort cleanup
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return $"{value[..maxLength]}...";
    }
}
