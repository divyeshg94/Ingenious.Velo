using Velo.SQL;
using Velo.Voice;

namespace Velo.Api.Services;

/// <summary>
/// Scopes a voice call's database access to the call's org (EF query filters + SQL Server RLS).
/// Voice requests are authenticated by Twilio's signature, not a JWT, so TenantResolutionMiddleware
/// never sets the tenant for them.
/// </summary>
public sealed class VoiceTenantScope(VeloDbContext db) : IVoiceTenantScope
{
    public Task EnterAsync(string orgId, CancellationToken ct) => TenantContextHelper.SetAsync(db, orgId, ct);
}
