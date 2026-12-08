using System.Collections.Concurrent;

namespace Velo.Voice.OnCall;

/// <summary>
/// Remembers which failed deployment each outbound call is about, keyed by Twilio's CallSid, and
/// spaces out calls per line so a flapping pipeline can't ring someone every few minutes.
/// </summary>
public interface IOnCallIncidentStore
{
    void Add(string callSid, FailedDeployment deployment);
    FailedDeployment? Find(string? callSid);

    /// <summary>Claims the line for a new call; false while the cooldown from the previous call runs.</summary>
    bool TryClaimLine(string linePhoneNumber, TimeSpan cooldown);

    /// <summary>Releases a claim when the call couldn't be placed, so the next failure can try again.</summary>
    void ReleaseLine(string linePhoneNumber);
}

/// <summary>
/// In-process store. Fine for a single API instance; a scaled-out deployment needs a shared store
/// because Twilio's callback can land on a different instance from the one that placed the call.
/// </summary>
public sealed class InMemoryOnCallIncidentStore(TimeProvider time) : IOnCallIncidentStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, (FailedDeployment Deployment, DateTimeOffset At)> _byCall = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastCallByLine = new();
    private readonly object _claimLock = new();

    public InMemoryOnCallIncidentStore() : this(TimeProvider.System) { }

    public void Add(string callSid, FailedDeployment deployment)
    {
        Prune();
        _byCall[callSid] = (deployment, time.GetUtcNow());
    }

    public FailedDeployment? Find(string? callSid)
    {
        if (string.IsNullOrEmpty(callSid)) return null;
        return _byCall.TryGetValue(callSid, out var entry) && time.GetUtcNow() - entry.At < Retention
            ? entry.Deployment
            : null;
    }

    public bool TryClaimLine(string linePhoneNumber, TimeSpan cooldown)
    {
        var key = VoiceOptions.NormalizePhone(linePhoneNumber);
        var now = time.GetUtcNow();
        lock (_claimLock)
        {
            if (_lastCallByLine.TryGetValue(key, out var last) && now - last < cooldown) return false;
            _lastCallByLine[key] = now;
            return true;
        }
    }

    public void ReleaseLine(string linePhoneNumber) =>
        _lastCallByLine.TryRemove(VoiceOptions.NormalizePhone(linePhoneNumber), out _);

    private void Prune()
    {
        var cutoff = time.GetUtcNow() - Retention;
        foreach (var (sid, entry) in _byCall)
            if (entry.At < cutoff) _byCall.TryRemove(sid, out _);
    }
}
