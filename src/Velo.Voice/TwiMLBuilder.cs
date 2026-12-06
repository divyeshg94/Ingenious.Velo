using System.Xml.Linq;

namespace Velo.Voice;

/// <summary>Builds the TwiML documents Velo returns to Twilio.</summary>
public static class TwiMLBuilder
{
    /// <summary>Hands the call to ConversationRelay, which streams speech to and from <paramref name="relayUrl"/>.</summary>
    public static string ConnectConversationRelay(string relayUrl, string welcomeGreeting, string? ttsVoice = null)
    {
        var relay = new XElement("ConversationRelay",
            new XAttribute("url", relayUrl),
            new XAttribute("welcomeGreeting", welcomeGreeting),
            new XAttribute("welcomeGreetingInterruptible", "speech"),
            new XAttribute("interruptible", "speech"));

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
