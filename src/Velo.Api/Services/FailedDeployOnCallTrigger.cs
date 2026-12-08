using Velo.Shared.Contracts;
using Velo.Shared.Models;
using Velo.SQL;
using Velo.Voice.OnCall;

namespace Velo.Api.Services;

/// <summary>
/// Turns a failed deployment run from the ADO webhook into a Velo On-Call phone call: works out
/// which pull requests went in since the pipeline's last good deploy, then asks the voice layer
/// to ring the project's on-call number. Runs in its own DI scope, tenant-scoped to the run's org.
/// </summary>
public sealed class FailedDeployOnCallTrigger(IServiceScopeFactory scopeFactory, ILogger<FailedDeployOnCallTrigger> logger)
{
    /// <summary>How far back to look for the last good deploy of the same pipeline.</summary>
    internal static readonly TimeSpan LastGoodLookback = TimeSpan.FromDays(30);

    /// <summary>How far before the last good deploy a merged PR may have been opened.</summary>
    internal static readonly TimeSpan PrOpenedLookback = TimeSpan.FromDays(60);

    /// <summary>Upper bound on PRs carried into the call and the work item.</summary>
    internal const int MaxPullRequests = 20;

    public static bool IsFailedDeployment(PipelineRunDto run) =>
        run.IsDeployment && string.Equals(run.Result, "failed", StringComparison.OrdinalIgnoreCase);

    public async Task<OnCallOutcome> TriggerAsync(PipelineRunDto failedRun, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var caller = scope.ServiceProvider.GetService<IFailedDeployCaller>();
        if (caller is null) return OnCallOutcome.VoiceDisabled;

        var db = scope.ServiceProvider.GetRequiredService<VeloDbContext>();
        await TenantContextHelper.SetAsync(db, failedRun.OrgId, ct);
        var repo = scope.ServiceProvider.GetRequiredService<IMetricsRepository>();

        var deployment = await BuildAsync(repo, failedRun, ct);
        var outcome = await caller.CallAsync(deployment, ct);
        logger.LogInformation("ONCALL: failed deploy {Pipeline} run {Run} -> {Outcome}",
            Velo.Api.Logging.LogSanitizer.SanitiseForLog(failedRun.PipelineName),
            Velo.Api.Logging.LogSanitizer.SanitiseForLog(failedRun.RunNumber),
            outcome);
        return outcome;
    }

    internal static async Task<FailedDeployment> BuildAsync(IMetricsRepository repo, PipelineRunDto failed, CancellationToken ct)
    {
        var runs = await repo.GetRunsInPeriodAsync(
            failed.OrgId, failed.ProjectId, failed.StartTime - LastGoodLookback, failed.StartTime, null, ct);

        var lastGood = runs
            .Where(r => r.AdoPipelineId == failed.AdoPipelineId
                        && r.Id != failed.Id
                        && string.Equals(r.Result, "succeeded", StringComparison.OrdinalIgnoreCase)
                        && r.FinishTime is not null
                        && r.FinishTime <= failed.StartTime)
            .OrderByDescending(r => r.FinishTime)
            .FirstOrDefault();

        var prs = new List<IncidentPullRequest>();
        if (lastGood?.FinishTime is { } since)
        {
            var events = await repo.GetPrEventsAsync(failed.OrgId, failed.ProjectId, since - PrOpenedLookback, ct);
            prs = events
                .Where(p => string.Equals(p.Status, "completed", StringComparison.OrdinalIgnoreCase)
                            && p.ClosedAt is { } closed && closed > since && closed <= failed.StartTime)
                .OrderByDescending(p => p.ClosedAt)
                .DistinctBy(p => p.PrId)
                .Take(MaxPullRequests)
                .Select(p => new IncidentPullRequest(p.PrId, p.Title ?? string.Empty))
                .ToList();
        }

        return new FailedDeployment(
            failed.OrgId,
            failed.ProjectId,
            failed.PipelineName,
            failed.RunNumber,
            failed.FinishTime ?? failed.StartTime,
            failed.TriggeredBy,
            lastGood?.FinishTime,
            prs);
    }
}
