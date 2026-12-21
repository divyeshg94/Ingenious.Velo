using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Velo.Shared.Contracts;
using Velo.Shared.Models;
using Velo.Shared.Models.Ado;

namespace Velo.Api.Services;

public interface IAdoWorkItemIngestService
{
    /// <summary>
    /// Loads the project's work item state transitions from the last
    /// <see cref="AdoWorkItemIngestService.WindowDays"/> days from Azure DevOps and stores
    /// the ones not already recorded. Returns how many were stored.
    /// Best-effort: ADO errors are logged and yield 0 rather than throwing.
    /// </summary>
    Task<int> IngestAsync(string orgId, string projectId, string adoAccessToken, CancellationToken cancellationToken);
}

/// <summary>
/// Backfills the work item state transitions that drive Rework Rate.
///
/// Without this, Rework Rate only sees transitions delivered by the workitem.updated
/// service hook after it is registered, so a new install shows "insufficient data"
/// until enough items change state. Sync calls this to load recent history:
///   1. WIQL: ids of the project's work items changed in the window, most recent first
///      (capped at <see cref="MaxWorkItems"/>).
///   2. For each id, the Updates API; every update that moved System.State becomes a
///      <see cref="WorkItemEventDto"/>, the same shape the webhook stores.
/// Requires the vso.work scope, which the extension already requests.
/// </summary>
public class AdoWorkItemIngestService(
    IMetricsRepository repo,
    IHttpClientFactory httpClientFactory,
    ILogger<AdoWorkItemIngestService> logger) : IAdoWorkItemIngestService
{
    /// <summary>Matches the DORA computation period.</summary>
    internal const int WindowDays = 30;

    /// <summary>Most recently changed items fetched per sync, to bound ADO calls.</summary>
    internal const int MaxWorkItems = 1000;

    private const int MaxConcurrency = 8;
    private const int UpdatesPageSize = 200;

    /// <summary>
    /// Pages read per item. The Updates API lists oldest first, so stopping early would
    /// drop the newest changes; 50 pages covers ADO's limit of 10,000 revisions per item.
    /// </summary>
    internal const int MaxUpdatePages = 50;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public async Task<int> IngestAsync(
        string orgId, string projectId, string adoAccessToken, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var windowStart = now.AddDays(-WindowDays);
        var baseUrl = $"https://dev.azure.com/{Uri.EscapeDataString(orgId)}/{Uri.EscapeDataString(projectId)}/_apis/wit";

        using var http = httpClientFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adoAccessToken);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var ids = await QueryChangedWorkItemIdsAsync(http, baseUrl, orgId, projectId, cancellationToken);
        if (ids.Count == 0) return 0;

        var events = new List<WorkItemEventDto>();
        var gate = new SemaphoreSlim(MaxConcurrency);
        var failed = 0;

        var tasks = ids.Select(async id =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var updates = await GetUpdatesAsync(http, baseUrl, id, cancellationToken);
                if (updates is null)
                {
                    Interlocked.Increment(ref failed);
                    return;
                }

                var transitions = updates
                    .Select(u => WorkItemStateTransitions.FromUpdate(u, orgId, projectId, id, now))
                    .Where(e => e is not null && e.ChangedAt >= windowStart && e.ChangedAt <= now.AddDays(1))
                    .Select(e => e!)
                    .ToList();

                if (transitions.Count == 0) return;
                lock (events) events.AddRange(transitions);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);

        logger.LogInformation(
            "WI_INGEST: {Transitions} state transitions from {Items} work items ({Failed} failed) — OrgId={OrgId}, ProjectId={ProjectId}",
            events.Count, ids.Count, failed,
            Velo.Api.Logging.LogSanitizer.SanitiseForLog(orgId),
            Velo.Api.Logging.LogSanitizer.SanitiseForLog(projectId));

        return events.Count == 0 ? 0 : await repo.SaveWorkItemEventsAsync(events, cancellationToken);
    }

    private async Task<List<int>> QueryChangedWorkItemIdsAsync(
        HttpClient http, string baseUrl, string orgId, string projectId, CancellationToken cancellationToken)
    {
        // @project resolves to the project in the URL. @Today keeps the query free of
        // locale-dependent date literals.
        var wiql = new
        {
            query = "SELECT [System.Id] FROM WorkItems " +
                    "WHERE [System.TeamProject] = @project " +
                    $"AND [System.ChangedDate] >= @Today - {WindowDays} " +
                    "ORDER BY [System.ChangedDate] DESC"
        };

        try
        {
            using var response = await http.PostAsJsonAsync(
                $"{baseUrl}/wiql?$top={MaxWorkItems}&api-version=7.1", wiql, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "WI_INGEST: WIQL query returned {Status} — OrgId={OrgId}, ProjectId={ProjectId}",
                    (int)response.StatusCode,
                    Velo.Api.Logging.LogSanitizer.SanitiseForLog(orgId),
                    Velo.Api.Logging.LogSanitizer.SanitiseForLog(projectId));
                return [];
            }

            var result = await response.Content.ReadFromJsonAsync<AdoWiqlResult>(_json, cancellationToken);
            return result?.WorkItems?
                .Select(w => w.Id)
                .Where(id => id > 0)
                .Distinct()
                .Take(MaxWorkItems)
                .ToList() ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "WI_INGEST: WIQL query failed — OrgId={OrgId}, ProjectId={ProjectId}",
                Velo.Api.Logging.LogSanitizer.SanitiseForLog(orgId),
                Velo.Api.Logging.LogSanitizer.SanitiseForLog(projectId));
            return [];
        }
    }

    /// <summary>All updates of one work item, or null when ADO could not be read.</summary>
    private async Task<List<AdoWorkItemResource>?> GetUpdatesAsync(
        HttpClient http, string baseUrl, int workItemId, CancellationToken cancellationToken)
    {
        var all = new List<AdoWorkItemResource>();
        try
        {
            for (var page = 0; page < MaxUpdatePages; page++)
            {
                var url = $"{baseUrl}/workItems/{workItemId}/updates" +
                          $"?$top={UpdatesPageSize}&$skip={page * UpdatesPageSize}&api-version=7.1";
                using var response = await http.GetAsync(url, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogDebug("WI_INGEST: Updates for WI={WI} returned {Status}", workItemId, (int)response.StatusCode);
                    return page == 0 ? null : all;
                }

                var list = await response.Content.ReadFromJsonAsync<AdoWorkItemUpdateList>(_json, cancellationToken);
                var value = list?.Value ?? [];
                all.AddRange(value);
                if (value.Count < UpdatesPageSize) return all;
            }

            logger.LogWarning(
                "WI_INGEST: WI={WI} has more than {Max} updates; later updates were not read",
                workItemId, MaxUpdatePages * UpdatesPageSize);
            return all;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "WI_INGEST: Updates for WI={WI} could not be read", workItemId);
            return null;
        }
    }
}
