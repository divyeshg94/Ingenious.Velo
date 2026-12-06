using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Velo.Voice;

/// <summary>
/// Messages exchanged with Twilio ConversationRelay over the WebSocket.
/// https://www.twilio.com/docs/voice/conversationrelay/websocket-messages
/// </summary>
public abstract record RelayInbound
{
    public static RelayInbound Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return new UnknownMessage(string.Empty);
        var type = Str(root, "type");

        return type switch
        {
            "setup" => new SetupMessage(
                Str(root, "callSid") ?? string.Empty,
                Str(root, "from"),
                Str(root, "to"),
                Str(root, "direction")),
            "prompt" => new PromptMessage(
                Str(root, "voicePrompt") ?? string.Empty,
                Str(root, "lang"),
                !root.TryGetProperty("last", out var last) || last.ValueKind != JsonValueKind.False),
            "interrupt" => new InterruptMessage(Str(root, "utteranceUntilInterrupt") ?? string.Empty),
            "dtmf" => new DtmfMessage(Str(root, "digit") ?? string.Empty),
            "error" => new ErrorMessage(Str(root, "description") ?? "unknown error"),
            _ => new UnknownMessage(type ?? string.Empty),
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

public sealed record SetupMessage(string CallSid, string? From, string? To, string? Direction) : RelayInbound;
public sealed record PromptMessage(string VoicePrompt, string? Lang, bool Last) : RelayInbound;
public sealed record InterruptMessage(string UtteranceUntilInterrupt) : RelayInbound;
public sealed record DtmfMessage(string Digit) : RelayInbound;
public sealed record ErrorMessage(string Description) : RelayInbound;
public sealed record UnknownMessage(string Type) : RelayInbound;

/// <summary>Outbound messages Velo sends to ConversationRelay.</summary>
public static class RelayOutbound
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Tokens are spoken text sent over a WebSocket, never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Text(string token, bool last) =>
        JsonSerializer.Serialize(new { type = "text", token, last }, Json);

    public static string End(string? handoffData = null) =>
        JsonSerializer.Serialize(new { type = "end", handoffData }, Json);
}
