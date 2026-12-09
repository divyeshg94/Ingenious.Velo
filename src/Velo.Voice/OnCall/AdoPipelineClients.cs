using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Velo.Voice.OnCall;

/// <summary>Who wrote a pull request, as Azure DevOps reports it.</summary>
public sealed record PullRequestAuthor(string? DisplayName, string? UniqueName);

/// <summary>Looks up who wrote each PR, so the call can name them and offer to bring them in.</summary>
public interface IPullRequestAuthorLookup
{
    /// <returns>Authors by PR id. PRs that couldn't be read are left out.</returns>
    Task<IReadOnlyDictionary<int, PullRequestAuthor>> FindContributorsAsync(VoiceLine line, IReadOnlyList<int> prIds, CancellationToken ct);
}

/// <summary>A pipeline run Velo started.</summary>
public sealed record StartedRun(int Id, string? Name);

/// <summary>Starts the line's rollback pipeline. Called only after a spoken yes.</summary>
public interface IRollbackStarter
{
    Task<StartedRun> StartAsync(VoiceLine line, FailedDeployment deployment, CancellationToken ct);
}

internal static class AdoRest
{
    internal const string ApiVersion = "7.1";

    internal static string ProjectUrl(VoiceLine line) =>
        $"{line.AdoBaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(line.OrgId)}/{Uri.EscapeDataString(line.ProjectId)}";

    internal static void Authorize(HttpRequestMessage request, string token) =>
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($":{token}")));
}

/// <summary>Reads PR authors with the line's pipeline token (Code: Read). Read-only.</summary>
public sealed class AdoPullRequestAuthorLookup(HttpClient http) : IPullRequestAuthorLookup
{
    public async Task<IReadOnlyDictionary<int, PullRequestAuthor>> FindContributorsAsync(
        VoiceLine line, IReadOnlyList<int> prIds, CancellationToken ct)
    {
        var found = new Dictionary<int, PullRequestAuthor>();
        if (string.IsNullOrWhiteSpace(line.AdoPipelineToken)) return found;

        foreach (var id in prIds.Distinct())
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{AdoRest.ProjectUrl(line)}/_apis/git/pullrequests/{id}?api-version={AdoRest.ApiVersion}");
            AdoRest.Authorize(request, line.AdoPipelineToken);

            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) continue;

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!json.RootElement.TryGetProperty("createdBy", out var createdBy) || createdBy.ValueKind != JsonValueKind.Object) continue;
            found[id] = new PullRequestAuthor(
                createdBy.TryGetProperty("displayName", out var name) ? name.GetString() : null,
                createdBy.TryGetProperty("uniqueName", out var unique) ? unique.GetString() : null);
        }

        return found;
    }
}

/// <summary>
/// Queues a run of the line's rollback pipeline with the line's pipeline token (Build: Read and execute).
/// The rollback itself is whatever that pipeline does; any approvals on its environments still apply.
/// </summary>
public sealed class AdoRollbackStarter(HttpClient http) : IRollbackStarter
{
    public async Task<StartedRun> StartAsync(VoiceLine line, FailedDeployment deployment, CancellationToken ct)
    {
        if (!line.CanRollBack)
            throw new ActionNotAttemptedException("This line has no RollbackPipelineId or AdoPipelineToken, so Velo can't start a rollback.");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{AdoRest.ProjectUrl(line)}/_apis/pipelines/{line.RollbackPipelineId}/runs?api-version={AdoRest.ApiVersion}")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        AdoRest.Authorize(request, line.AdoPipelineToken!);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Azure DevOps refused to start the rollback ({(int)response.StatusCode}).", null, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = json.RootElement;
        return new StartedRun(
            root.GetProperty("id").GetInt32(),
            root.TryGetProperty("name", out var name) ? name.GetString() : null);
    }
}
