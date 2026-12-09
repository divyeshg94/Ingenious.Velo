using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Velo.Voice.OnCall;

/// <summary>Calls a PR author in. Called only after a spoken yes from the on-call engineer.</summary>
public interface IAuthorCaller
{
    /// <returns>The Twilio CallSid of the call to the author.</returns>
    Task<string> CallAsync(VoiceLine line, FailedDeployment deployment, IncidentPullRequest pr, CancellationToken ct);
}

/// <summary>
/// Places the call from the line's own number to the author's number in the line's contacts. When they
/// answer, <see cref="VoiceEndpoints.AuthorTwimlPath"/> reads them a short brief about their PR and
/// offers to connect them to the on-call engineer. The author never gets the line's question-and-answer agent.
/// </summary>
public sealed class AuthorCaller(
    IOptions<VoiceOptions> options,
    ITwilioCallPlacer placer,
    IOnCallIncidentStore store,
    ILogger<AuthorCaller> logger) : IAuthorCaller
{
    public async Task<string> CallAsync(VoiceLine line, FailedDeployment deployment, IncidentPullRequest pr, CancellationToken ct)
    {
        var number = line.FindContactNumber(pr.AuthorId)
                     ?? throw new ActionNotAttemptedException("The PR author isn't one of this line's contacts.");
        if (string.IsNullOrWhiteSpace(line.OnCallNumber))
            throw new ActionNotAttemptedException("The line has no on-call number to connect the author to.");

        var url = VoiceEndpoints.BuildPublicUrl(options.Value.PublicBaseUrl, "https", VoiceEndpoints.AuthorTwimlPath, null);
        var callSid = await placer.PlaceCallAsync(line.PhoneNumber, number, url, ct);
        store.AddContributorCall(callSid, new AuthorCall(line.PhoneNumber, number, line.OnCallNumber, deployment.ContributorBrief(pr)));
        logger.LogInformation("VOICE ONCALL: placed author call {CallSid} about PR {PrId}", VoiceLog.Safe(callSid), pr.PrId);
        return callSid;
    }
}
