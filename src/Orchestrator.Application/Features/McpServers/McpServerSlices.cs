using FluentValidation;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Application.Features.Tools;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.McpServers;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Application.Features.McpServers;

public sealed record McpServerResponse(
    Guid Id,
    string Name,
    string Description,
    string TransportType,
    bool IsEnabled,
    string? Command,
    string? Arguments,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string? EndpointUrl,
    IReadOnlyDictionary<string, string> Headers,
    string ConnectionStatus,
    DateTimeOffset? LastTestedAtUtc,
    DateTimeOffset? LastSyncedAtUtc,
    string? LastErrorMessage,
    int SyncedToolsCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static McpServerResponse FromDomain(McpServer server) =>
        new(
            server.Id,
            server.Name,
            server.Description,
            server.TransportType.ToString(),
            server.IsEnabled,
            server.Command,
            server.Arguments,
            server.EnvironmentVariables,
            server.EndpointUrl,
            server.Headers.ToDictionary(
                kv => kv.Key,
                kv => kv.Key.Contains("Authorization", StringComparison.OrdinalIgnoreCase) ||
                      kv.Key.Contains("Token", StringComparison.OrdinalIgnoreCase) ||
                      kv.Key.Contains("Key", StringComparison.OrdinalIgnoreCase)
                    ? "***MASKED***"
                    : kv.Value),
            server.ConnectionStatus.ToString(),
            server.LastTestedAtUtc,
            server.LastSyncedAtUtc,
            server.LastErrorMessage,
            server.SyncedToolsCount,
            server.CreatedAtUtc,
            server.UpdatedAtUtc);
}

public sealed record McpToolSyncResultResponse(
    Guid McpServerId,
    string McpServerName,
    int DiscoveredCount,
    int CreatedCount,
    int UpdatedCount,
    DateTimeOffset SyncedAtUtc,
    IReadOnlyList<RegisteredToolResponse> Tools);

// 1. List MCP Servers
public sealed record ListMcpServersQuery : IQuery<IReadOnlyList<McpServerResponse>>;

public sealed class ListMcpServersHandler(IMcpServerRepository repository)
    : IQueryHandler<ListMcpServersQuery, IReadOnlyList<McpServerResponse>>
{
    public async Task<Result<IReadOnlyList<McpServerResponse>>> HandleAsync(
        ListMcpServersQuery query,
        CancellationToken cancellationToken = default)
    {
        var servers = await repository.ListAsync(cancellationToken);
        IReadOnlyList<McpServerResponse> list = servers.Select(McpServerResponse.FromDomain).ToList();
        return Result.Success(list);
    }
}

// 2. Get MCP Server By Id
public sealed record GetMcpServerByIdQuery(Guid Id) : IQuery<McpServerResponse>;

public sealed class GetMcpServerByIdHandler(IMcpServerRepository repository)
    : IQueryHandler<GetMcpServerByIdQuery, McpServerResponse>
{
    public async Task<Result<McpServerResponse>> HandleAsync(
        GetMcpServerByIdQuery query,
        CancellationToken cancellationToken = default)
    {
        var server = await repository.GetByIdAsync(query.Id, cancellationToken);
        if (server is null)
        {
            return Result.Failure<McpServerResponse>(McpServerErrors.NotFound(query.Id));
        }

        return Result.Success(McpServerResponse.FromDomain(server));
    }
}

// 3. Create MCP Server
public sealed record CreateMcpServerCommand(
    string Name,
    string Description,
    string TransportType,
    bool IsEnabled,
    string? Command,
    string? Arguments,
    IReadOnlyDictionary<string, string>? EnvironmentVariables,
    string? EndpointUrl,
    IReadOnlyDictionary<string, string>? Headers) : ICommand<McpServerResponse>;

public sealed class CreateMcpServerValidator : AbstractValidator<CreateMcpServerCommand>
{
    public CreateMcpServerValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Description).MaximumLength(500);
        RuleFor(x => x.TransportType).NotEmpty();
    }
}

public sealed class CreateMcpServerHandler(
    IMcpServerRepository repository,
    IValidator<CreateMcpServerCommand> validator)
    : ICommandHandler<CreateMcpServerCommand, McpServerResponse>
{
    public async Task<Result<McpServerResponse>> HandleAsync(
        CreateMcpServerCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            var err = validation.Errors[0];
            return Result.Failure<McpServerResponse>(Error.Validation($"McpServers.{err.PropertyName}", err.ErrorMessage));
        }

        if (!Enum.TryParse<McpTransportType>(command.TransportType, ignoreCase: true, out var transport))
        {
            return Result.Failure<McpServerResponse>(
                Error.Validation("McpServers.InvalidTransport", "TransportType must be Stdio, Sse, or StreamableHttp."));
        }

        if (await repository.ExistsByNameAsync(command.Name, null, cancellationToken))
        {
            return Result.Failure<McpServerResponse>(McpServerErrors.DuplicateName);
        }

        var createResult = McpServer.Create(
            command.Name,
            command.Description,
            transport,
            command.IsEnabled,
            command.Command,
            command.Arguments,
            command.EnvironmentVariables,
            command.EndpointUrl,
            command.Headers);

        if (createResult.IsFailure)
        {
            return Result.Failure<McpServerResponse>(createResult.Error);
        }

        await repository.AddAsync(createResult.Value, cancellationToken);
        return Result.Success(McpServerResponse.FromDomain(createResult.Value));
    }
}

// 4. Update MCP Server
public sealed record UpdateMcpServerCommand(
    Guid Id,
    string Name,
    string Description,
    string TransportType,
    bool IsEnabled,
    string? Command,
    string? Arguments,
    IReadOnlyDictionary<string, string>? EnvironmentVariables,
    string? EndpointUrl,
    IReadOnlyDictionary<string, string>? Headers) : ICommand<McpServerResponse>;

public sealed class UpdateMcpServerHandler(IMcpServerRepository repository)
    : ICommandHandler<UpdateMcpServerCommand, McpServerResponse>
{
    public async Task<Result<McpServerResponse>> HandleAsync(
        UpdateMcpServerCommand command,
        CancellationToken cancellationToken = default)
    {
        var server = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (server is null)
        {
            return Result.Failure<McpServerResponse>(McpServerErrors.NotFound(command.Id));
        }

        if (!Enum.TryParse<McpTransportType>(command.TransportType, ignoreCase: true, out var transport))
        {
            return Result.Failure<McpServerResponse>(
                Error.Validation("McpServers.InvalidTransport", "TransportType must be Stdio, Sse, or StreamableHttp."));
        }

        if (await repository.ExistsByNameAsync(command.Name, command.Id, cancellationToken))
        {
            return Result.Failure<McpServerResponse>(McpServerErrors.DuplicateName);
        }

        var updateResult = server.Update(
            command.Name,
            command.Description,
            transport,
            command.IsEnabled,
            command.Command,
            command.Arguments,
            command.EnvironmentVariables,
            command.EndpointUrl,
            command.Headers);

        if (updateResult.IsFailure)
        {
            return Result.Failure<McpServerResponse>(updateResult.Error);
        }

        await repository.UpdateAsync(server, cancellationToken);
        return Result.Success(McpServerResponse.FromDomain(server));
    }
}

// 5. Delete MCP Server
public sealed record DeleteMcpServerCommand(Guid Id) : ICommand;

public sealed class DeleteMcpServerHandler(
    IMcpServerRepository repository,
    IToolRegistryRepository toolRepository)
    : ICommandHandler<DeleteMcpServerCommand>
{
    public async Task<Result> HandleAsync(
        DeleteMcpServerCommand command,
        CancellationToken cancellationToken = default)
    {
        var server = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (server is null)
        {
            return Result.Failure(McpServerErrors.NotFound(command.Id));
        }

        await toolRepository.DeleteByMcpServerIdAsync(server.Id, cancellationToken);
        await repository.DeleteAsync(server, cancellationToken);
        return Result.Success();
    }
}

// 6. Test MCP Server Connection
public sealed record TestMcpServerConnectionCommand(Guid Id) : ICommand<McpConnectionTestResult>;

public sealed class TestMcpServerConnectionHandler(
    IMcpServerRepository repository,
    IMcpClientService mcpClient)
    : ICommandHandler<TestMcpServerConnectionCommand, McpConnectionTestResult>
{
    public async Task<Result<McpConnectionTestResult>> HandleAsync(
        TestMcpServerConnectionCommand command,
        CancellationToken cancellationToken = default)
    {
        var server = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (server is null)
        {
            return Result.Failure<McpConnectionTestResult>(McpServerErrors.NotFound(command.Id));
        }

        var testResult = await mcpClient.TestConnectionAsync(server, cancellationToken);
        server.RecordConnectionTest(testResult.Succeeded, testResult.Succeeded ? null : testResult.Message);
        await repository.UpdateAsync(server, cancellationToken);

        return Result.Success(testResult);
    }
}

// 7. Sync Tools from MCP Server into Tool Registry
public sealed record SyncMcpServerToolsCommand(Guid Id) : ICommand<McpToolSyncResultResponse>;

public sealed class SyncMcpServerToolsHandler(
    IMcpServerRepository serverRepository,
    IToolRegistryRepository toolRepository,
    IMcpClientService mcpClient)
    : ICommandHandler<SyncMcpServerToolsCommand, McpToolSyncResultResponse>
{
    public async Task<Result<McpToolSyncResultResponse>> HandleAsync(
        SyncMcpServerToolsCommand command,
        CancellationToken cancellationToken = default)
    {
        var server = await serverRepository.GetByIdAsync(command.Id, cancellationToken);
        if (server is null)
        {
            return Result.Failure<McpToolSyncResultResponse>(McpServerErrors.NotFound(command.Id));
        }

        var discovered = await mcpClient.DiscoverToolsAsync(server, cancellationToken);
        var serverSlug = RegisteredTool.NormalizeUniqueName(server.Name);

        var createdCount = 0;
        var updatedCount = 0;
        var syncedTools = new List<RegisteredTool>(discovered.Count);

        foreach (var descriptor in discovered)
        {
            var uniqueName = $"mcp.{serverSlug}.{RegisteredTool.NormalizeUniqueName(descriptor.RemoteName)}";
            var existing = await toolRepository.GetByUniqueNameAsync(uniqueName, cancellationToken);

            if (existing is not null)
            {
                existing.UpdateMcpSchema(
                    descriptor.DisplayName,
                    descriptor.Description,
                    descriptor.InputJsonSchema,
                    server.Name);
                syncedTools.Add(existing);
                updatedCount++;
            }
            else
            {
                var (category, riskLevel) = RegisteredTool.InferCategoryAndRisk(
                    descriptor.RemoteName,
                    descriptor.Description,
                    descriptor.ReadOnlyHint,
                    descriptor.DestructiveHint);

                var createdResult = RegisteredTool.Create(
                    uniqueName: uniqueName,
                    displayName: descriptor.DisplayName,
                    description: descriptor.Description,
                    sourceType: ToolSourceType.McpServer,
                    category: category,
                    riskLevel: riskLevel,
                    requiresApproval: riskLevel == ToolRiskLevel.High,
                    maxOutputTokens: ToolOutputPolicy.DefaultMaxOutputTokens,
                    inputJsonSchema: descriptor.InputJsonSchema,
                    isEnabled: true,
                    mcpServerId: server.Id,
                    mcpServerName: server.Name,
                    remoteToolName: descriptor.RemoteName);

                if (createdResult.IsSuccess)
                {
                    syncedTools.Add(createdResult.Value);
                    createdCount++;
                }
            }
        }

        if (syncedTools.Count > 0)
        {
            await toolRepository.UpsertBatchAsync(syncedTools, cancellationToken);
        }

        var allServerTools = (await toolRepository.ListAsync(cancellationToken))
            .Where(t => t.McpServerId == server.Id)
            .ToList();

        server.RecordToolSync(allServerTools.Count);
        await serverRepository.UpdateAsync(server, cancellationToken);

        return Result.Success(new McpToolSyncResultResponse(
            server.Id,
            server.Name,
            discovered.Count,
            createdCount,
            updatedCount,
            DateTimeOffset.UtcNow,
            allServerTools.Select(RegisteredToolResponse.FromDomain).ToList()));
    }
}
