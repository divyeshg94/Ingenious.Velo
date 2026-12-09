using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Velo.Voice.OnCall;

/// <summary>Opens the incident work item in Azure DevOps. Called only after a spoken yes.</summary>
public interface IIncidentWorkItemCreator
{
    /// <returns>The new work item's id.</returns>
    Task<int> CreateAsync(VoiceLine line, FailedDeployment deployment, CancellationToken ct);
}

/// <summary>
/// Creates the work item with the line's own Azure DevOps token (Work Items read and write only).
/// The ADO webhook Velo listens to carries no credential, so the line brings its own.
/// </summary>
public sealed class AdoIncidentWorkItemCreator(HttpClient http) : IIncidentWorkItemCreator
{
    internal const string ApiVersion = "7.1";

    public async Task<int> CreateAsync(VoiceLine line, FailedDeployment deployment, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(line.AdoWorkItemToken))
            throw new ActionNotAttemptedException("This line has no AdoWorkItemToken, so Velo can't open work items for it.");

        var type = string.IsNullOrWhiteSpace(line.IncidentWorkItemType) ? "Bug" : line.IncidentWorkItemType.Trim();
        var url = $"{line.AdoBaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(line.OrgId)}/{Uri.EscapeDataString(line.ProjectId)}" +
                  $"/_apis/wit/workitems/${Uri.EscapeDataString(type)}?api-version={ApiVersion}";

        var html = string.Join("<br>", deployment.WorkItemDescription()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => WebUtility.HtmlEncode(l.TrimEnd('\r'))));

        var patch = new List<object>
        {
            new { op = "add", path = "/fields/System.Title", value = deployment.WorkItemTitle() },
            new { op = "add", path = "/fields/System.Description", value = html },
            new { op = "add", path = "/fields/System.Tags", value = "velo-oncall; failed-deploy" },
        };
        // Bugs show Repro Steps, not Description, on their form.
        if (type.Equals("Bug", StringComparison.OrdinalIgnoreCase))
            patch.Add(new { op = "add", path = "/fields/Microsoft.VSTS.TCM.ReproSteps", value = html });

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($":{line.AdoWorkItemToken}")));

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Azure DevOps refused the work item ({(int)response.StatusCode}).", null, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.GetProperty("id").GetInt32();
    }
}
