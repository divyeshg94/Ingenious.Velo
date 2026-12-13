namespace Velo.Voice;

/// <summary>One turn of the spoken conversation, kept in memory for the life of the call.</summary>
public sealed record VoiceTurn(VoiceSpeaker Speaker, string Text);

public enum VoiceSpeaker { Caller, Velo }

/// <summary>What Velo knows about the call: who, which project, and the data preloaded at setup.</summary>
public sealed record VoiceCallContext(
    string CallSid,
    string OrgId,
    string ProjectId,
    string PreloadedContext);

/// <summary>Streams Velo's spoken reply to the caller's latest words, token by token.</summary>
public interface IVoiceReplyGenerator
{
    IAsyncEnumerable<string> StreamReplyAsync(
        VoiceCallContext call,
        IReadOnlyList<VoiceTurn> history,
        CancellationToken ct);

    /// <summary>
    /// Gets ready to answer (sign-in token, client) while the greeting plays, so the caller's first
    /// question doesn't wait for it. Must not throw.
    /// </summary>
    Task WarmUpAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Loads the project data a call needs (DORA, pipelines, PRs) as one text block.
/// Implemented by the host (Velo.Api), which owns tenant scoping. Implementations must release
/// database connections before returning: the call itself can last many minutes.
/// </summary>
public interface IVoiceContextLoader
{
    Task<string> LoadAsync(VoiceLine line, CancellationToken ct);

    public static string Format(string dora, string pipelines, string prs) => $"""
        ## DORA Metrics
        {dora}

        ## Recent Pipeline Runs
        {pipelines}

        ## Pull Request Insights
        {prs}
        """;
}

internal static class VoiceLog
{
    /// <summary>Strips control characters from values received over the wire before they reach a log sink.</summary>
    public static string Safe(string? value, int maxLen = 200)
    {
        if (string.IsNullOrEmpty(value)) return "(empty)";
        var clean = new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return clean.Length > maxLen ? clean[..maxLen] + "…" : clean;
    }
}
