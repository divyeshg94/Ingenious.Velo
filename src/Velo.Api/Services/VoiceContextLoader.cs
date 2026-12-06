using Velo.Agent;
using Velo.SQL;
using Velo.Voice;

namespace Velo.Api.Services;

/// <summary>
/// Loads a voice call's project data in its own short-lived DI scope, scoped to the line's org
/// (EF query filters + SQL Server RLS). Voice requests are authenticated by Twilio's signature,
/// not a JWT, so TenantResolutionMiddleware never sets the tenant for them.
///
/// The scope (and the SQL connection TenantContextHelper opens) is disposed before returning,
/// so a long phone call doesn't hold a pooled connection.
/// </summary>
public sealed class VoiceContextLoader(IServiceScopeFactory scopeFactory) : IVoiceContextLoader
{
    public async Task<string> LoadAsync(VoiceLine line, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VeloDbContext>();
        await TenantContextHelper.SetAsync(db, line.OrgId, ct);

        var data = scope.ServiceProvider.GetRequiredService<IAgentDataProvider>();
        var dora = await data.GetDoraContextAsync(line.OrgId, line.ProjectId, ct);
        var pipelines = await data.GetPipelineContextAsync(line.OrgId, line.ProjectId, ct);
        var prs = await data.GetPrContextAsync(line.OrgId, line.ProjectId, ct);

        return IVoiceContextLoader.Format(dora, pipelines, prs);
    }
}
