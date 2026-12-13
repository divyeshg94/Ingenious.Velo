using System.Xml.Linq;

namespace Velo.Voice;

/// <summary>Builds the TwiML documents Velo returns to Twilio.</summary>
public static class TwiMLBuilder
{
    /// <summary>Hands the call to ConversationRelay, which streams speech to and from <paramref name="relayUrl"/>.</summary>
    /// <param name="keypadInput">
    /// Turns on DTMF so the caller can type a PIN. Keypresses (and speech) then also cut the greeting short,
    /// because ConversationRelay doesn't report input during speech unless it interrupts.
    /// </param>
    /// <param name="speech">Speech recognition and interruption settings; null leaves Twilio's defaults.</param>
    public static string ConnectConversationRelay(
        string relayUrl, string welcomeGreeting, string? ttsVoice = null, bool keypadInput = false, SpeechOptions? speech = null)
    {
        var interruptBy = keypadInput ? "any" : "speech";
        var relay = new XElement("ConversationRelay",
            new XAttribute("url", relayUrl),
            new XAttribute("welcomeGreeting", welcomeGreeting),
            new XAttribute("welcomeGreetingInterruptible", interruptBy),
            new XAttribute("interruptible", interruptBy));

        if (keypadInput)
            relay.Add(new XAttribute("dtmfDetection", "true"));

        if (!string.IsNullOrWhiteSpace(ttsVoice))
            relay.Add(new XAttribute("voice", ttsVoice));

        if (speech is not null) AddSpeech(relay, speech);

        return Document(new XElement("Connect", relay));
    }

    private static readonly string[] Sensitivities = ["high", "medium", "low"];

    private static void AddSpeech(XElement relay, SpeechOptions speech)
    {
        if (!string.IsNullOrWhiteSpace(speech.TranscriptionProvider))
            relay.Add(new XAttribute("transcriptionProvider", speech.TranscriptionProvider.Trim()));
        // Flux is Deepgram's: with any other provider (or the account's default, which may be Google),
        // leave the model out so that provider uses its own default.
        var fluxElsewhere = string.Equals(speech.SpeechModel?.Trim(), "flux", StringComparison.OrdinalIgnoreCase) && !speech.UsesFlux;
        if (!string.IsNullOrWhiteSpace(speech.SpeechModel) && !fluxElsewhere)
            relay.Add(new XAttribute("speechModel", speech.SpeechModel.Trim()));
        // Twilio rejects values outside 0.5 to 0.9, and the setting only means something with Flux.
        if (speech.UsesFlux && speech.EndOfTurnThreshold is >= 0.5 and <= 0.9 and var eot)
            relay.Add(new XAttribute("eotThreshold", eot.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture)));
        if (speech.IgnoreBackchannel)
            relay.Add(new XAttribute("ignoreBackchannel", "true"));
        var sensitivity = speech.InterruptSensitivity?.Trim().ToLowerInvariant();
        if (sensitivity is not null && Sensitivities.Contains(sensitivity))
            relay.Add(new XAttribute("interruptSensitivity", sensitivity));
    }

    /// <summary>Reads a PR author their brief and waits for one keypress, posted to <paramref name="actionUrl"/>.</summary>
    public static string BriefAndGatherOneDigit(string brief, string actionUrl, string noAnswerMessage) =>
        Document(
            new XElement("Gather",
                new XAttribute("input", "dtmf"),
                new XAttribute("numDigits", "1"),
                new XAttribute("timeout", "10"),
                new XAttribute("action", actionUrl),
                new XAttribute("method", "POST"),
                new XElement("Say", brief)),
            new XElement("Say", noAnswerMessage),
            new XElement("Hangup"));

    /// <summary>Says a line, then rings <paramref name="to"/> with the line's own number as caller ID.</summary>
    public static string SayAndDial(string message, string callerId, string to) =>
        Document(
            new XElement("Say", message),
            new XElement("Dial",
                new XAttribute("callerId", callerId),
                new XAttribute("timeout", "30"),
                new XElement("Number", to)));

    public static string SayAndHangUp(string message) =>
        Document(new XElement("Say", message), new XElement("Hangup"));

    private static string Document(params object[] verbs) =>
        new XDeclaration("1.0", "UTF-8", null) + Environment.NewLine +
        new XElement("Response", verbs).ToString(SaveOptions.DisableFormatting);
}
