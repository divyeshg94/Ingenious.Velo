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
}

/// <summary>
/// Scopes data access to one tenant for the life of a call (EF filters + SQL Server RLS session context).
/// Implemented by the host (Velo.Api) because the tenant plumbing lives there.
/// </summary>
public interface IVoiceTenantScope
{
    Task EnterAsync(string orgId, CancellationToken ct);
}
