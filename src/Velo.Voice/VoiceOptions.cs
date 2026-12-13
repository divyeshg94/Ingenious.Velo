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

    /// <summary>Twilio account auth token: validates X-Twilio-Signature and authenticates outbound calls. Keep in Key Vault.</summary>
    public string TwilioAuthToken { get; set; } = string.Empty;

    /// <summary>Twilio Account SID. Needed only to place on-call calls.</summary>
    public string TwilioAccountSid { get; set; } = string.Empty;

    /// <summary>Minimum minutes between on-call calls from one line, so a flapping pipeline can't ring someone nonstop.</summary>
    public int OnCallCooldownMinutes { get; set; } = 15;

    /// <summary>Greeting for a call Velo places about a failed deploy.</summary>
    public string OnCallGreeting { get; set; } = "Hi, this is Velo On-Call. A deployment just failed.";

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

    /// <summary>
    /// How Twilio hears the caller and decides they've finished speaking. The defaults use Deepgram's
    /// Flux model, which detects the end of a turn itself, so Velo starts answering sooner and is cut
    /// off less often by mistake.
    /// </summary>
    public SpeechOptions Speech { get; set; } = new();

    /// <summary>Maps a Twilio phone number to the Velo org and project it speaks for.</summary>
    public List<VoiceLine> Lines { get; set; } = [];

    /// <summary>Caps how many questions one call can ask, so a single call can't run up unbounded model spend.</summary>
    public int MaxPromptsPerCall { get; set; } = 40;

    /// <summary>
    /// Calls a public line (<see cref="VoiceLine.AllowAnyCaller"/>) takes per UTC day before it starts
    /// turning callers away. 0 turns the cap off. Lines with a PIN or an allowed-callers list aren't counted.
    /// </summary>
    public int PublicLineMaxCallsPerDay { get; set; } = 50;

    /// <summary>The public page at /voice/try that tells hackathon judges how to try Velo On-Call.</summary>
    public JudgePageOptions JudgePage { get; set; } = new();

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

    /// <summary>The line that rings someone when this project's deployment fails, if one is set up.</summary>
    public VoiceLine? FindOnCallLine(string orgId, string projectId) =>
        Lines.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l.OnCallNumber) &&
            string.Equals(l.OrgId, orgId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(l.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));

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

    /// <summary>
    /// Number Velo calls when this project's deployment fails. Must also be in
    /// <see cref="AllowedCallers"/> (or the line must allow any caller). Empty means no on-call calls.
    /// </summary>
    public string? OnCallNumber { get; set; }

    /// <summary>
    /// Azure DevOps personal access token with Work Items (Read and write) scope only, used to open the
    /// incident after the engineer says yes. Keep it in Key Vault. Empty means Velo can't open incidents.
    /// </summary>
    public string? AdoWorkItemToken { get; set; }

    /// <summary>Work item type for incidents. Bug by default; use Issue for Basic-process projects.</summary>
    public string IncidentWorkItemType { get; set; } = "Bug";

    /// <summary>
    /// Azure DevOps personal access token with Build (Read and execute) and Code (Read) scopes, used to look
    /// up who wrote each PR and to start the rollback pipeline after the engineer says yes. Keep it in Key Vault.
    /// Empty means no author names, no author calls and no rollback.
    /// </summary>
    public string? AdoPipelineToken { get; set; }

    /// <summary>
    /// Id of the pipeline Velo starts when the engineer says yes to a rollback. That pipeline holds the team's own
    /// rollback (for example swapping deployment slots back). Empty means Velo never offers a rollback.
    /// </summary>
    public int? RollbackPipelineId { get; set; }

    /// <summary>Name Velo says for the rollback pipeline, for example "Rollback Prod". Optional.</summary>
    public string? RollbackPipelineName { get; set; }

    /// <summary>
    /// People Velo may call in about their PR, matched on their Azure DevOps unique name (usually their
    /// sign-in email). Nobody else is ever called.
    /// </summary>
    public List<VoiceContact> Contacts { get; set; } = [];

    public bool CanRollBack => RollbackPipelineId is > 0 && !string.IsNullOrWhiteSpace(AdoPipelineToken);

    /// <summary>The phone number for an Azure DevOps user, if they are one of this line's contacts.</summary>
    public string? FindContactNumber(string? adoUniqueName)
    {
        if (string.IsNullOrWhiteSpace(adoUniqueName)) return null;
        return Contacts.FirstOrDefault(c =>
                string.Equals(c.AdoUser?.Trim(), adoUniqueName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(c.PhoneNumber))
            ?.PhoneNumber;
    }

    /// <summary>Azure DevOps base URL. Only changed in tests.</summary>
    public string AdoBaseUrl { get; set; } = "https://dev.azure.com";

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

/// <summary>Someone Velo may call in about a failed deploy.</summary>
public sealed class VoiceContact
{
    /// <summary>Azure DevOps unique name, usually the sign-in email.</summary>
    public string AdoUser { get; set; } = string.Empty;

    /// <summary>E.164 phone number.</summary>
    public string PhoneNumber { get; set; } = string.Empty;
}

public enum LineStatus { NotConfigured, PinNotConfigured, CallerNotAllowed, Allowed }

public sealed record LineResolution(LineStatus Status, VoiceLine? Line);

/// <summary>
/// The judge test page. It's served only when <see cref="PhoneNumber"/> belongs to a line with
/// <see cref="VoiceLine.AllowAnyCaller"/>, so a number guarding real project data is never published.
/// </summary>
public sealed class JudgePageOptions
{
    /// <summary>The public demo line's number (E.164). Empty means no page.</summary>
    public string PhoneNumber { get; set; } = string.Empty;

    /// <summary>Link to the source code. Only https links are shown.</summary>
    public string? RepoUrl { get; set; }

    /// <summary>Link to the demo video. Only https links are shown.</summary>
    public string? VideoUrl { get; set; }
}

/// <summary>Speech recognition and interruption settings passed to ConversationRelay.</summary>
public sealed class SpeechOptions
{
    /// <summary>Speech-to-text provider. Empty uses the account's default.</summary>
    public string? TranscriptionProvider { get; set; } = "Deepgram";

    /// <summary>Speech-to-text model. "flux" lets Deepgram end the caller's turn; empty uses the provider default.</summary>
    public string? SpeechModel { get; set; } = "flux";

    /// <summary>
    /// How sure Flux must be that the caller finished before Velo answers, 0.5 to 0.9 (Twilio's default 0.8).
    /// Lower answers sooner but may talk over a caller who paused. Only used with Flux.
    /// </summary>
    public double? EndOfTurnThreshold { get; set; }

    /// <summary>Keeps "yeah", "uh-huh" and "okay" from cutting Velo off mid-answer.</summary>
    public bool IgnoreBackchannel { get; set; } = true;

    /// <summary>"high", "medium" or "low": how much speech it takes to cut Velo off. Empty uses Twilio's default (high).</summary>
    public string? InterruptSensitivity { get; set; }

    /// <summary>True when Deepgram Flux decides the end of the caller's turn.</summary>
    public bool UsesFlux =>
        string.Equals(SpeechModel?.Trim(), "flux", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(TranscriptionProvider?.Trim(), "Deepgram", StringComparison.OrdinalIgnoreCase);
}
