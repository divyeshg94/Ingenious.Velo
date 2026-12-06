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

    public static string SayAndHangUp(string message) =>
        Document(new XElement("Say", message), new XElement("Hangup"));

    private static string Document(params object[] verbs) =>
        new XDeclaration("1.0", "UTF-8", null) + Environment.NewLine +
        new XElement("Response", verbs).ToString(SaveOptions.DisableFormatting);
}
