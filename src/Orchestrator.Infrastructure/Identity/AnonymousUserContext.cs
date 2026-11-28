using Orchestrator.Application.Common.Interfaces;

namespace Orchestrator.Infrastructure.Identity;

/// <summary>
/// Phase 001 No-Auth implementation of ICurrentUserContext.
/// Acts as the architectural seam to be replaced by JWT/Claims HttpContextUserContext in Phase 002+.
/// </summary>
public sealed class AnonymousUserContext : ICurrentUserContext
{
    public string UserId => "00000000-0000-0000-0000-000000000001";
    public string UserName => "system-developer";
    public string TenantId => "default-tenant";
    public bool IsAuthenticated => false;
}
