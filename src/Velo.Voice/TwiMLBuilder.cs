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
    public static string ConnectConversationRelay(string relayUrl, string welcomeGreeting, string? ttsVoice = null, bool keypadInput = false)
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

        return Document(new XElement("Connect", relay));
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
