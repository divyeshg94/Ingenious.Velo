namespace Velo.Voice;

/// <summary>
/// Caps how many calls a public line (<see cref="VoiceLine.AllowAnyCaller"/>) takes per UTC day, so a
/// number printed on the judge page can't run up unbounded Twilio and model spend. Lines with a PIN
/// or an allowed-callers list aren't counted. Counts are kept in memory, like the rest of Velo On-Call's
/// call state, so they reset when the API restarts.
/// </summary>
public interface IPublicLineCallLimiter
{
    /// <summary>Counts one call on the line and returns false once today's cap is reached.</summary>
    bool TryStartCall(VoiceLine line, int maxCallsPerDay);
}

public sealed class InMemoryPublicLineCallLimiter(TimeProvider time) : IPublicLineCallLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateOnly Day, int Count)> _counts = new(StringComparer.Ordinal);

    public bool TryStartCall(VoiceLine line, int maxCallsPerDay)
    {
        if (!line.AllowAnyCaller || maxCallsPerDay <= 0) return true;

        var key = VoiceOptions.NormalizePhone(line.PhoneNumber);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        lock (_gate)
        {
            var (day, count) = _counts.TryGetValue(key, out var entry) ? entry : (today, 0);
            if (day != today) count = 0;
            if (count >= maxCallsPerDay) return false;
            _counts[key] = (today, count + 1);
            return true;
        }
    }
}
