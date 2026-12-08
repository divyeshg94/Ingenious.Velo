using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Velo.Voice.OnCall;

public enum OnCallOutcome { VoiceDisabled, NoOnCallLine, LineNotUsable, CoolingDown, CallFailed, CallPlaced }

/// <summary>Rings the on-call engineer for a failed deployment.</summary>
public interface IFailedDeployCaller
{
    Task<OnCallOutcome> CallAsync(FailedDeployment deployment, CancellationToken ct);
}

public sealed class FailedDeployCaller(
    IOptions<VoiceOptions> options,
    ITwilioCallPlacer placer,
    IOnCallIncidentStore store,
    ILogger<FailedDeployCaller> logger) : IFailedDeployCaller
{
    public async Task<OnCallOutcome> CallAsync(FailedDeployment deployment, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Enabled) return OnCallOutcome.VoiceDisabled;

        var line = o.FindOnCallLine(deployment.OrgId, deployment.ProjectId);
        if (line is null) return OnCallOutcome.NoOnCallLine;

        // Same checks the TwiML endpoint applies when the call connects; fail here so no call is paid for.
        var resolution = o.ResolveLine("outbound-api", line.PhoneNumber, line.OnCallNumber);
        if (resolution.Status != LineStatus.Allowed)
        {
            logger.LogWarning("VOICE ONCALL: line can't place on-call calls ({Status}); is the on-call number in AllowedCallers and a PIN set?",
                resolution.Status);
            return OnCallOutcome.LineNotUsable;
        }

        if (!store.TryClaimLine(line.PhoneNumber, TimeSpan.FromMinutes(Math.Max(0, o.OnCallCooldownMinutes))))
        {
            logger.LogInformation("VOICE ONCALL: skipped a call for {Pipeline}; the line called someone recently",
                VoiceLog.Safe(deployment.PipelineName));
            return OnCallOutcome.CoolingDown;
        }

        try
        {
            var twimlUrl = VoiceEndpoints.BuildPublicUrl(o.PublicBaseUrl, "https", VoiceEndpoints.TwimlPath, null);
            var callSid = await placer.PlaceCallAsync(line.PhoneNumber, line.OnCallNumber!, twimlUrl, ct);
            store.Add(callSid, deployment);
            logger.LogInformation("VOICE ONCALL: placed call {CallSid} for failed run {Run} of {Pipeline}",
                VoiceLog.Safe(callSid), VoiceLog.Safe(deployment.RunNumber), VoiceLog.Safe(deployment.PipelineName));
            return OnCallOutcome.CallPlaced;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            store.ReleaseLine(line.PhoneNumber);
            logger.LogError(ex, "VOICE ONCALL: could not place the on-call call for {Pipeline}", VoiceLog.Safe(deployment.PipelineName));
            return OnCallOutcome.CallFailed;
        }
    }
}
