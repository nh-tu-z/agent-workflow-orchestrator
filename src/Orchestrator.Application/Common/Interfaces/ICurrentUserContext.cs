namespace Orchestrator.Application.Common.Interfaces;

public interface ICurrentUserContext
{
    string UserId { get; }
    string UserName { get; }
    string TenantId { get; }
    bool IsAuthenticated { get; }
}
