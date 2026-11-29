using Orchestrator.Domain.Common;

namespace Orchestrator.Domain.Agents;

public static class AgentErrors
{
    public static Error NotFound(Guid id) =>
        Error.NotFound("Agents.NotFound", $"Agent with ID '{id}' was not found.");

    public static readonly Error DuplicateName =
        Error.Conflict("Agents.DuplicateName", "An agent with the specified name already exists.");

    public static readonly Error InvalidTemperature =
        Error.Validation("Agents.InvalidTemperature", "Agent temperature must be between 0.0 and 2.0.");
}

public sealed class Agent : AggregateRoot<Guid>
{
    private readonly List<string> _tools = [];

    private Agent()
    {
    }

    private Agent(
        Guid id,
        string name,
        string role,
        string description,
        string modelProvider,
        string modelId,
        string systemPrompt,
        double temperature,
        int maxTokens,
        IEnumerable<string> tools,
        bool exposeAsTool = false) : base(id)
    {
        Name = name;
        Role = role;
        Description = description;
        ModelProvider = modelProvider;
        ModelId = modelId;
        SystemPrompt = systemPrompt;
        Temperature = temperature;
        MaxTokens = maxTokens;
        IsActive = true;
        ExposeAsTool = exposeAsTool;
        _tools.AddRange(tools.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    public string Name { get; private set; } = string.Empty;
    public string Role { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public string ModelProvider { get; private set; } = string.Empty;
    public string ModelId { get; private set; } = string.Empty;
    public string SystemPrompt { get; private set; } = string.Empty;
    public double Temperature { get; private set; } = 0.2;
    public int MaxTokens { get; private set; } = 4096;
    public bool IsActive { get; private set; } = true;
    public bool ExposeAsTool { get; private set; }
    public IReadOnlyList<string> Tools => _tools.AsReadOnly();

    public static Result<Agent> Create(
        string name,
        string role,
        string description,
        string modelProvider,
        string modelId,
        string systemPrompt,
        double temperature = 0.2,
        int maxTokens = 4096,
        IEnumerable<string>? tools = null,
        bool exposeAsTool = false)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure<Agent>(Error.Validation("Agents.NameRequired", "Agent name is required."));
        }

        if (temperature is < 0.0 or > 2.0)
        {
            return Result.Failure<Agent>(AgentErrors.InvalidTemperature);
        }

        var agent = new Agent(
            Guid.NewGuid(),
            name.Trim(),
            role.Trim(),
            description.Trim(),
            string.IsNullOrWhiteSpace(modelProvider) ? "OpenAI" : modelProvider.Trim(),
            string.IsNullOrWhiteSpace(modelId) ? "gpt-4o" : modelId.Trim(),
            systemPrompt.Trim(),
            temperature,
            maxTokens <= 0 ? 4096 : maxTokens,
            tools ?? [],
            exposeAsTool);

        return Result.Success(agent);
    }

    public Result Update(
        string name,
        string role,
        string description,
        string modelProvider,
        string modelId,
        string systemPrompt,
        double temperature,
        int maxTokens,
        bool isActive,
        IEnumerable<string>? tools,
        bool exposeAsTool = false)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure(Error.Validation("Agents.NameRequired", "Agent name is required."));
        }

        if (temperature is < 0.0 or > 2.0)
        {
            return Result.Failure(AgentErrors.InvalidTemperature);
        }

        Name = name.Trim();
        Role = role.Trim();
        Description = description.Trim();
        ModelProvider = modelProvider.Trim();
        ModelId = modelId.Trim();
        SystemPrompt = systemPrompt.Trim();
        Temperature = temperature;
        MaxTokens = maxTokens <= 0 ? 4096 : maxTokens;
        IsActive = isActive;
        ExposeAsTool = exposeAsTool;

        _tools.Clear();
        if (tools is not null)
        {
            _tools.AddRange(tools.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        Touch();
        return Result.Success();
    }
}
