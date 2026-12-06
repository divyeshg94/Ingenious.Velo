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

    /// <summary>Twilio voice for text-to-speech. Empty uses the ConversationRelay default.</summary>
    public string? TtsVoice { get; set; }

    /// <summary>Maps a Twilio phone number to the Velo org and project it speaks for.</summary>
    public List<VoiceLine> Lines { get; set; } = [];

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
}
