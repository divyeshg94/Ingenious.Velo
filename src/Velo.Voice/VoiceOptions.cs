namespace Velo.Voice;

/// <summary>
/// Configuration for Velo On-Call (bound from the "Voice" section).
/// Voice is disabled unless <see cref="Enabled"/> is true, so existing deployments are unaffected.
/// </summary>
public sealed class VoiceOptions
{
    public const string SectionName = "Voice";

    public bool Enabled { get; set; }

    /// <summary>
    /// Public https base URL Twilio uses to reach this API (e.g. https://api.example.com).
    /// Used to rebuild the exact URL Twilio signed, and to build the wss:// relay URL.
    /// Container Apps terminate TLS in front of Kestrel, so the request's own scheme/host can't be trusted for this.
    /// </summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>Twilio account auth token; used only to validate X-Twilio-Signature. Keep in Key Vault.</summary>
    public string TwilioAuthToken { get; set; } = string.Empty;

    /// <summary>Microsoft Foundry project endpoint used for voice replies.</summary>
    public string FoundryEndpoint { get; set; } = string.Empty;

    /// <summary>Model deployment for voice. Pick a fast, low-latency chat model.</summary>
    public string DeploymentName { get; set; } = string.Empty;

    public string? TenantId { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }

    public string WelcomeGreeting { get; set; } =
        "Hi, this is Velo On-Call. Ask me how your deployments are doing.";

    /// <summary>Greeting on lines that need a PIN. Keypresses cut it short.</summary>
    public string PinGreeting { get; set; } =
        "Hi, this is Velo On-Call. Please enter your PIN on the keypad, then press pound. You can also say it.";

    /// <summary>Wrong PIN entries allowed before Velo hangs up.</summary>
    public int MaxPinAttempts { get; set; } = 3;

    /// <summary>Twilio voice for text-to-speech. Empty uses the ConversationRelay default.</summary>
    public string? TtsVoice { get; set; }

    /// <summary>Maps a Twilio phone number to the Velo org and project it speaks for.</summary>
    public List<VoiceLine> Lines { get; set; } = [];

    /// <summary>Caps how many questions one call can ask, so a single call can't run up unbounded model spend.</summary>
    public int MaxPromptsPerCall { get; set; } = 40;

    /// <summary>
    /// Picks the line for a call and checks the other party may use it.
    /// Inbound calls are matched on the number dialled (To); calls Velo places are matched on the
    /// number they come from (From). Only that side is considered, so a configured caller number
    /// can never pull a call into its own org.
    /// </summary>
    public LineResolution ResolveLine(string? direction, string? from, string? to)
    {
        var outbound = direction?.StartsWith("outbound", StringComparison.OrdinalIgnoreCase) == true;
        var line = FindLine(outbound ? from : to);
        if (line is null) return new LineResolution(LineStatus.NotConfigured, null);

        // A line with real project data must have a PIN; only a public demo line may go without.
        if (!line.AllowAnyCaller && !line.RequiresPin) return new LineResolution(LineStatus.PinNotConfigured, line);

        var otherParty = outbound ? to : from;
        return line.Allows(otherParty)
            ? new LineResolution(LineStatus.Allowed, line)
            : new LineResolution(LineStatus.CallerNotAllowed, line);
    }

    public VoiceLine? FindLine(string? phoneNumber)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber)) return null;
        var normalized = NormalizePhone(phoneNumber);
        return Lines.FirstOrDefault(l => NormalizePhone(l.PhoneNumber) == normalized);
    }

    internal static string NormalizePhone(string phone) =>
        new(phone.Where(c => char.IsDigit(c) || c == '+').ToArray());
}

public sealed class VoiceLine
{
    public string PhoneNumber { get; set; } = string.Empty;
    public string OrgId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>
    /// Phone numbers (E.164) allowed to talk to this line. Anyone else is turned away before any
    /// project data is loaded. Caller ID can be spoofed, so treat this as a gate for demo and
    /// on-call use, not as strong authentication.
    /// </summary>
    public List<string> AllowedCallers { get; set; } = [];

    /// <summary>
    /// Lets any caller use the line. Only for a line whose org holds public demo data
    /// (for example the hackathon judges' line). Off by default.
    /// </summary>
    public bool AllowAnyCaller { get; set; }

    /// <summary>
    /// Digits the caller must enter (keypad or spoken) before any project data is loaded.
    /// Required on every line except a public demo line (<see cref="AllowAnyCaller"/>).
    /// Keep it in Key Vault, not appsettings.
    /// </summary>
    public string? Pin { get; set; }

    public bool RequiresPin => !string.IsNullOrWhiteSpace(Pin);

    public bool PinMatches(string? entered)
    {
        if (!RequiresPin || string.IsNullOrEmpty(entered)) return false;
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(Pin!.Trim()),
            System.Text.Encoding.UTF8.GetBytes(entered));
    }

    public bool Allows(string? phoneNumber)
    {
        if (AllowAnyCaller) return true;
        if (string.IsNullOrWhiteSpace(phoneNumber)) return false;
        var normalized = VoiceOptions.NormalizePhone(phoneNumber);
        return AllowedCallers.Any(c => VoiceOptions.NormalizePhone(c) == normalized);
    }
}

public enum LineStatus { NotConfigured, PinNotConfigured, CallerNotAllowed, Allowed }

public sealed record LineResolution(LineStatus Status, VoiceLine? Line);
