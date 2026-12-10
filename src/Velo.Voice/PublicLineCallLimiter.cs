namespace Velo.Voice;

/// <summary>
/// Caps how many calls a public line (<see cref="VoiceLine.AllowAnyCaller"/>) takes per UTC day, so a
/// number printed on the judge page can't run up unbounded Twilio and model spend. Lines with a PIN
/// or an allowed-callers list aren't counted. Counts are kept in memory, like the rest of Velo On-Call's
/// call state, so they reset when the API restarts.
/// </summary>
public interface IPublicLineCallLimiter
{
    /// <summary>
    /// Counts one call on the line and returns false once today's cap is reached. A webhook Twilio
    /// sends again for a call that was already let in (same <paramref name="callSid"/>) isn't counted twice.
    /// </summary>
    bool TryStartCall(VoiceLine line, string? callSid, int maxCallsPerDay);
}

public sealed class InMemoryPublicLineCallLimiter(TimeProvider time) : IPublicLineCallLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateOnly Day, HashSet<string> Admitted, int Count)> _lines = new(StringComparer.Ordinal);

    public bool TryStartCall(VoiceLine line, string? callSid, int maxCallsPerDay)
    {
        if (!line.AllowAnyCaller || maxCallsPerDay <= 0) return true;

        var key = VoiceOptions.NormalizePhone(line.PhoneNumber);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        lock (_gate)
        {
            if (!_lines.TryGetValue(key, out var entry) || entry.Day != today)
                entry = (today, new HashSet<string>(StringComparer.Ordinal), 0);

            if (!string.IsNullOrEmpty(callSid) && entry.Admitted.Contains(callSid)) return true;
            if (entry.Count >= maxCallsPerDay) return false;

            if (!string.IsNullOrEmpty(callSid)) entry.Admitted.Add(callSid);
            _lines[key] = (today, entry.Admitted, entry.Count + 1);
            return true;
        }
    }
}
