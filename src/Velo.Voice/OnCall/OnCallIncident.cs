using System.Text;

namespace Velo.Voice.OnCall;

/// <summary>A pull request that went in since the last good deploy.</summary>
public sealed record IncidentPullRequest(int PrId, string Title);

/// <summary>
/// A failed deployment Velo is calling the on-call engineer about. Built by the host from its own
/// pipeline and PR data; never from text in the call.
/// </summary>
public sealed record FailedDeployment(
    string OrgId,
    string ProjectId,
    string PipelineName,
    string RunNumber,
    DateTimeOffset FailedAt,
    string? TriggeredBy,
    DateTimeOffset? LastGoodDeployAt,
    IReadOnlyList<IncidentPullRequest> PullRequests)
{
    /// <summary>How many PRs are named out loud; the rest are counted.</summary>
    internal const int MaxSpokenPullRequests = 3;

    /// <summary>The opening Velo speaks once the engineer is through any PIN check.</summary>
    public string SpokenBrief()
    {
        var sb = new StringBuilder();
        sb.Append($"The {Clean(PipelineName)} deployment, run {Clean(RunNumber)}, failed");
        if (!string.IsNullOrWhiteSpace(TriggeredBy)) sb.Append($". It was started by {Clean(TriggeredBy)}");
        sb.Append(". ");

        if (PullRequests.Count == 0)
        {
            sb.Append(LastGoodDeployAt is null
                ? "I don't have a recent good deploy to compare against, so I can't say which pull requests are new. "
                : "No pull requests were merged since the last good deploy. ");
        }
        else
        {
            sb.Append(PullRequests.Count == 1
                ? "One pull request went in since the last good deploy: "
                : $"{PullRequests.Count} pull requests went in since the last good deploy. ");
            var named = PullRequests.Take(MaxSpokenPullRequests).Select(p => $"number {p.PrId}, {Clean(p.Title)}");
            sb.Append(string.Join("; ", named));
            if (PullRequests.Count > MaxSpokenPullRequests)
                sb.Append($"; and {PullRequests.Count - MaxSpokenPullRequests} more");
            sb.Append(". ");
        }

        sb.Append(IncidentQuestion);
        return sb.ToString();
    }

    internal const string IncidentQuestion = "Should I open an incident work item for this? Please say yes or no.";

    /// <summary>The block added to the model's context for the rest of the call.</summary>
    public string ContextBlock(int? workItemId, bool outcomeUnknown = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Failed deployment (the reason for this call)");
        sb.AppendLine($"Pipeline: {Clean(PipelineName)}, run {Clean(RunNumber)}, failed at {FailedAt:u}.");
        if (!string.IsNullOrWhiteSpace(TriggeredBy)) sb.AppendLine($"Started by: {Clean(TriggeredBy)}");
        sb.AppendLine(LastGoodDeployAt is null
            ? "Last good deploy: none on record."
            : $"Last good deploy: {LastGoodDeployAt:u}.");
        if (PullRequests.Count == 0) sb.AppendLine("Pull requests merged since then: none on record.");
        foreach (var pr in PullRequests) sb.AppendLine($"- PR {pr.PrId}: {Clean(pr.Title)}");
        sb.AppendLine(workItemId is not null
            ? $"Incident work item: opened as work item {workItemId}."
            : outcomeUnknown
                ? "Incident work item: an attempt to open one could not be confirmed; the caller must check Azure DevOps."
                : "Incident work item: not opened.");
        return sb.ToString();
    }

    /// <summary>Title for the work item Velo opens on a spoken yes.</summary>
    public string WorkItemTitle() => Truncate($"Failed deployment: {Clean(PipelineName)} run {Clean(RunNumber)}", 250);

    /// <summary>Plain-text description; the creator HTML-encodes it.</summary>
    public string WorkItemDescription()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"The {Clean(PipelineName)} deployment (run {Clean(RunNumber)}) failed at {FailedAt:u}.");
        if (!string.IsNullOrWhiteSpace(TriggeredBy)) sb.AppendLine($"Started by {Clean(TriggeredBy)}.");
        sb.AppendLine(LastGoodDeployAt is null
            ? "No earlier good deploy is on record."
            : $"Last good deploy: {LastGoodDeployAt:u}.");
        if (PullRequests.Count > 0)
        {
            sb.AppendLine("Pull requests merged since then:");
            foreach (var pr in PullRequests) sb.AppendLine($"- PR {pr.PrId}: {Clean(pr.Title)}");
        }
        sb.AppendLine("Opened by Velo On-Call after the on-call engineer said yes on the phone.");
        return sb.ToString();
    }

    /// <summary>Titles and names come from Azure DevOps; keep them single-line and bounded before they're spoken.</summary>
    internal static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown";
        var oneLine = new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return Truncate(oneLine, 120);
    }

    private static string Truncate(string value, int max) => value.Length > max ? value[..max] : value;
}
