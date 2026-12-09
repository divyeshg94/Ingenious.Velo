using System.Text;

namespace Velo.Voice.OnCall;

/// <summary>A pull request that went in since the last good deploy.</summary>
/// <param name="AuthorName">Display name of the PR's creator, when Azure DevOps returned it.</param>
/// <param name="AuthorId">The creator's Azure DevOps unique name (usually their sign-in email); matched against a line's contacts.</param>
public sealed record IncidentPullRequest(int PrId, string Title, string? AuthorName = null, string? AuthorId = null);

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

    /// <summary>The opening Velo speaks once the engineer is through any PIN check, followed by the incident question.</summary>
    public string SpokenBrief() => SpokenSummary() + IncidentQuestion;

    /// <summary>What failed and which PRs went in, ending with a space so a question can follow.</summary>
    public string SpokenSummary()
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
            var named = PullRequests.Take(MaxSpokenPullRequests).Select(SpokenPr);
            sb.Append(string.Join("; ", named));
            if (PullRequests.Count > MaxSpokenPullRequests)
                sb.Append($"; and {PullRequests.Count - MaxSpokenPullRequests} more");
            sb.Append(". ");
        }

        return sb.ToString();
    }

    private static string SpokenPr(IncidentPullRequest p) =>
        string.IsNullOrWhiteSpace(p.AuthorName)
            ? $"number {p.PrId}, {Clean(p.Title)}"
            : $"number {p.PrId}, {Clean(p.Title)}, by {Clean(p.AuthorName)}";

    internal const string IncidentQuestion = "Should I open an incident work item for this? Please say yes or no.";

    /// <summary>The facts added to the model's context for the rest of the call.</summary>
    public string ContextBlock()
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Failed deployment (the reason for this call)");
        sb.AppendLine($"Pipeline: {Clean(PipelineName)}, run {Clean(RunNumber)}, failed at {FailedAt:u}.");
        if (!string.IsNullOrWhiteSpace(TriggeredBy)) sb.AppendLine($"Started by: {Clean(TriggeredBy)}");
        sb.AppendLine(LastGoodDeployAt is null
            ? "Last good deploy: none on record."
            : $"Last good deploy: {LastGoodDeployAt:u}.");
        if (PullRequests.Count == 0) sb.AppendLine("Pull requests merged since then: none on record.");
        foreach (var pr in PullRequests)
            sb.AppendLine(string.IsNullOrWhiteSpace(pr.AuthorName)
                ? $"- PR {pr.PrId}: {Clean(pr.Title)}"
                : $"- PR {pr.PrId}: {Clean(pr.Title)} (by {Clean(pr.AuthorName)})");
        return sb.ToString();
    }

    /// <summary>What Velo says to a PR author it calls in. Names only their own PR.</summary>
    public string ContributorBrief(IncidentPullRequest pr) =>
        $"Hi {Clean(pr.AuthorName)}, this is Velo On-Call. The {Clean(PipelineName)} deployment, run {Clean(RunNumber)}, failed. " +
        $"Your pull request number {pr.PrId}, {Clean(pr.Title)}, went in since the last good deploy, " +
        "and the on-call engineer asked me to bring you in. Press 1 to be connected to them now, or just hang up.";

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
            foreach (var pr in PullRequests)
                sb.AppendLine(string.IsNullOrWhiteSpace(pr.AuthorName)
                    ? $"- PR {pr.PrId}: {Clean(pr.Title)}"
                    : $"- PR {pr.PrId}: {Clean(pr.Title)} (by {Clean(pr.AuthorName)})");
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
