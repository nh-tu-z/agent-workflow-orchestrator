using Orchestrator.Application.Common.Interfaces;
using Orchestrator.Domain.AgentConfigs;

namespace Orchestrator.Infrastructure.AgentProviders;

public sealed class AgentUsageProviderRegistry(IEnumerable<IAgentUsageProviderService> services)
    : IAgentUsageProviderRegistry
{
    private readonly Dictionary<AiAgentProviderType, IAgentUsageProviderService> _services =
        services.ToDictionary(s => s.ProviderType);

    public IAgentUsageProviderService? Resolve(AiAgentProviderType providerType) =>
        _services.GetValueOrDefault(providerType);
}
