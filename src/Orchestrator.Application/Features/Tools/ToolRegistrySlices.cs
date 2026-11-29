using FluentValidation;
using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Application.Common.Messaging;
using Orchestrator.Domain.Common;
using Orchestrator.Domain.Tools;

namespace Orchestrator.Application.Features.Tools;

public sealed record RegisteredToolResponse(
    Guid Id,
    string UniqueName,
    string DisplayName,
    string Description,
    string SourceType,
    string Category,
    string RiskLevel,
    bool RequiresApproval,
    int MaxOutputTokens,
    string InputJsonSchema,
    bool IsEnabled,
    Guid? McpServerId,
    string? McpServerName,
    string? RemoteToolName,
    Guid? TargetAgentId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc)
{
    public static RegisteredToolResponse FromDomain(RegisteredTool tool) =>
        new(
            tool.Id,
            tool.UniqueName,
            tool.DisplayName,
            tool.Description,
            tool.SourceType.ToString(),
            tool.Category.ToString(),
            tool.RiskLevel.ToString(),
            tool.RequiresApproval,
            tool.MaxOutputTokens,
            tool.InputJsonSchema,
            tool.IsEnabled,
            tool.McpServerId,
            tool.McpServerName,
            tool.RemoteToolName,
            tool.TargetAgentId,
            tool.CreatedAtUtc,
            tool.UpdatedAtUtc);
}

// 1. List Registered Tools with Filters
public sealed record ListRegisteredToolsQuery(
    string? Category = null,
    string? RiskLevel = null,
    string? SourceType = null,
    Guid? McpServerId = null,
    string? Search = null) : IQuery<IReadOnlyList<RegisteredToolResponse>>;

public sealed class ListRegisteredToolsHandler(IToolRegistryRepository repository)
    : IQueryHandler<ListRegisteredToolsQuery, IReadOnlyList<RegisteredToolResponse>>
{
    public async Task<Result<IReadOnlyList<RegisteredToolResponse>>> HandleAsync(
        ListRegisteredToolsQuery query,
        CancellationToken cancellationToken = default)
    {
        var tools = await repository.ListAsync(cancellationToken);
        var filtered = tools.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(query.Category) &&
            Enum.TryParse<ToolCategory>(query.Category, ignoreCase: true, out var category))
        {
            filtered = filtered.Where(t => t.Category == category);
        }

        if (!string.IsNullOrWhiteSpace(query.RiskLevel) &&
            Enum.TryParse<ToolRiskLevel>(query.RiskLevel, ignoreCase: true, out var riskLevel))
        {
            filtered = filtered.Where(t => t.RiskLevel == riskLevel);
        }

        if (!string.IsNullOrWhiteSpace(query.SourceType) &&
            Enum.TryParse<ToolSourceType>(query.SourceType, ignoreCase: true, out var sourceType))
        {
            filtered = filtered.Where(t => t.SourceType == sourceType);
        }

        if (query.McpServerId.HasValue)
        {
            filtered = filtered.Where(t => t.McpServerId == query.McpServerId.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            filtered = filtered.Where(t =>
                t.UniqueName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                t.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        IReadOnlyList<RegisteredToolResponse> result = filtered
            .Select(RegisteredToolResponse.FromDomain)
            .ToList();

        return Result.Success(result);
    }
}

// 2. Register Custom / Built-in Tool Slice
public sealed record RegisterCustomToolCommand(
    string UniqueName,
    string DisplayName,
    string Description,
    string Category = "Data",
    string RiskLevel = "Low",
    bool? RequiresApproval = null,
    int MaxOutputTokens = ToolOutputPolicy.DefaultMaxOutputTokens,
    string? InputJsonSchema = null,
    bool IsEnabled = true) : ICommand<RegisteredToolResponse>;

public sealed class RegisterCustomToolValidator : AbstractValidator<RegisterCustomToolCommand>
{
    public RegisterCustomToolValidator()
    {
        RuleFor(x => x.UniqueName).NotEmpty().MaximumLength(150);
        RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(150);
        RuleFor(x => x.MaxOutputTokens)
            .InclusiveBetween(ToolOutputPolicy.MinOutputTokens, ToolOutputPolicy.HardLimitMaxTokens);
    }
}

public sealed class RegisterCustomToolHandler(
    IToolRegistryRepository repository,
    IValidator<RegisterCustomToolCommand> validator)
    : ICommandHandler<RegisterCustomToolCommand, RegisteredToolResponse>
{
    public async Task<Result<RegisteredToolResponse>> HandleAsync(
        RegisterCustomToolCommand command,
        CancellationToken cancellationToken = default)
    {
        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
        {
            var err = validation.Errors[0];
            return Result.Failure<RegisteredToolResponse>(Error.Validation($"Tools.{err.PropertyName}", err.ErrorMessage));
        }

        if (!Enum.TryParse<ToolCategory>(command.Category, ignoreCase: true, out var category))
        {
            return Result.Failure<RegisteredToolResponse>(
                Error.Validation("Tools.InvalidCategory", "Category must be Data, Action, or AgentAsTool."));
        }

        if (!Enum.TryParse<ToolRiskLevel>(command.RiskLevel, ignoreCase: true, out var riskLevel))
        {
            return Result.Failure<RegisteredToolResponse>(
                Error.Validation("Tools.InvalidRiskLevel", "RiskLevel must be Low, Medium, or High."));
        }

        var normalizedName = RegisteredTool.NormalizeUniqueName(command.UniqueName);
        if (await repository.ExistsByUniqueNameAsync(normalizedName, null, cancellationToken))
        {
            return Result.Failure<RegisteredToolResponse>(ToolRegistryErrors.DuplicateUniqueName);
        }

        var createResult = RegisteredTool.Create(
            normalizedName,
            command.DisplayName,
            command.Description,
            category == ToolCategory.AgentAsTool ? ToolSourceType.AgentAsTool : ToolSourceType.BuiltIn,
            category,
            riskLevel,
            command.RequiresApproval,
            command.MaxOutputTokens,
            command.InputJsonSchema,
            command.IsEnabled);

        if (createResult.IsFailure)
        {
            return Result.Failure<RegisteredToolResponse>(createResult.Error);
        }

        await repository.AddAsync(createResult.Value, cancellationToken);
        return Result.Success(RegisteredToolResponse.FromDomain(createResult.Value));
    }
}

// 3. Update Tool Governance (Category Data/Action, RiskLevel Low/Medium/High, MaxOutputTokens <= 25000)
public sealed record UpdateToolGovernanceCommand(
    Guid Id,
    string? DisplayName,
    string? Description,
    string Category,
    string RiskLevel,
    bool? RequiresApproval,
    int MaxOutputTokens,
    bool IsEnabled) : ICommand<RegisteredToolResponse>;

public sealed class UpdateToolGovernanceHandler(IToolRegistryRepository repository)
    : ICommandHandler<UpdateToolGovernanceCommand, RegisteredToolResponse>
{
    public async Task<Result<RegisteredToolResponse>> HandleAsync(
        UpdateToolGovernanceCommand command,
        CancellationToken cancellationToken = default)
    {
        var tool = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (tool is null)
        {
            return Result.Failure<RegisteredToolResponse>(ToolRegistryErrors.NotFound(command.Id));
        }

        if (!Enum.TryParse<ToolCategory>(command.Category, ignoreCase: true, out var category))
        {
            return Result.Failure<RegisteredToolResponse>(
                Error.Validation("Tools.InvalidCategory", "Category must be Data, Action, or AgentAsTool."));
        }

        if (!Enum.TryParse<ToolRiskLevel>(command.RiskLevel, ignoreCase: true, out var riskLevel))
        {
            return Result.Failure<RegisteredToolResponse>(
                Error.Validation("Tools.InvalidRiskLevel", "RiskLevel must be Low, Medium, or High."));
        }

        var updateResult = tool.UpdateGovernance(
            command.DisplayName,
            command.Description,
            category,
            riskLevel,
            command.RequiresApproval,
            command.MaxOutputTokens,
            command.IsEnabled);

        if (updateResult.IsFailure)
        {
            return Result.Failure<RegisteredToolResponse>(updateResult.Error);
        }

        await repository.UpdateAsync(tool, cancellationToken);
        return Result.Success(RegisteredToolResponse.FromDomain(tool));
    }
}

// 4. Delete Registered Tool
public sealed record DeleteRegisteredToolCommand(Guid Id) : ICommand;

public sealed class DeleteRegisteredToolHandler(IToolRegistryRepository repository)
    : ICommandHandler<DeleteRegisteredToolCommand>
{
    public async Task<Result> HandleAsync(
        DeleteRegisteredToolCommand command,
        CancellationToken cancellationToken = default)
    {
        var tool = await repository.GetByIdAsync(command.Id, cancellationToken);
        if (tool is null)
        {
            return Result.Failure(ToolRegistryErrors.NotFound(command.Id));
        }

        await repository.DeleteAsync(tool, cancellationToken);
        return Result.Success();
    }
}

// 5. Invoke Tool Preview (Direct Test with < 25k Token Truncation & Pagination)
public sealed record InvokeToolPreviewCommand(
    string UniqueName,
    string ArgumentsJson = "{}") : ICommand<ToolInvocationOutcome>;

public sealed class InvokeToolPreviewHandler(
    IToolRegistryRepository repository,
    IToolExecutionService executionService)
    : ICommandHandler<InvokeToolPreviewCommand, ToolInvocationOutcome>
{
    public async Task<Result<ToolInvocationOutcome>> HandleAsync(
        InvokeToolPreviewCommand command,
        CancellationToken cancellationToken = default)
    {
        var tool = await repository.GetByUniqueNameAsync(command.UniqueName, cancellationToken);
        if (tool is null)
        {
            return Result.Failure<ToolInvocationOutcome>(ToolRegistryErrors.NotFoundByName(command.UniqueName));
        }

        var outcome = await executionService.InvokeToolAsync(
            tool.UniqueName,
            string.IsNullOrWhiteSpace(command.ArgumentsJson) ? "{}" : command.ArgumentsJson,
            runId: null,
            nodeId: null,
            cancellationToken);

        return Result.Success(outcome);
    }
}

// 6. Read Paginated Tool Output Page by Cursor
public sealed record ReadToolOutputPageQuery(
    string Cursor,
    int Page = 1) : IQuery<ToolOutputPageResult>;

public sealed class ReadToolOutputPageHandler(IToolExecutionService executionService)
    : IQueryHandler<ReadToolOutputPageQuery, ToolOutputPageResult>
{
    public async Task<Result<ToolOutputPageResult>> HandleAsync(
        ReadToolOutputPageQuery query,
        CancellationToken cancellationToken = default)
    {
        var pageResult = await executionService.ReadPagedOutputAsync(
            query.Cursor,
            Math.Max(1, query.Page),
            cancellationToken);

        if (pageResult is null)
        {
            return Result.Failure<ToolOutputPageResult>(
                Error.NotFound("Tools.PaginationCursorNotFound", $"Pagination cursor '{query.Cursor}' was not found or has expired."));
        }

        return Result.Success(pageResult);
    }
}
