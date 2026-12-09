using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Velo.Voice.OnCall;

/// <summary>Places an outbound call through Twilio and returns its CallSid.</summary>
public interface ITwilioCallPlacer
{
    Task<string> PlaceCallAsync(string from, string to, string twimlUrl, CancellationToken ct);
}

/// <summary>
/// Calls Twilio's REST API directly (POST /2010-04-01/Accounts/{sid}/Calls.json) so Velo needs
/// no Twilio SDK. When the engineer answers, Twilio fetches <c>twimlUrl</c>, which is Velo's own
/// signed TwiML endpoint, and the call continues on ConversationRelay like an inbound one.
/// </summary>
public sealed class TwilioRestCallPlacer(HttpClient http, Microsoft.Extensions.Options.IOptions<VoiceOptions> options) : ITwilioCallPlacer
{
    internal const string ApiBase = "https://api.twilio.com";

    /// <summary>Seconds Twilio lets the phone ring before giving up.</summary>
    internal const int RingTimeoutSeconds = 30;

    public async Task<string> PlaceCallAsync(string from, string to, string twimlUrl, CancellationToken ct)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.TwilioAccountSid) || string.IsNullOrWhiteSpace(o.TwilioAuthToken))
            throw new ActionNotAttemptedException("Voice:TwilioAccountSid and Voice:TwilioAuthToken are required to place calls.");

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{ApiBase}/2010-04-01/Accounts/{Uri.EscapeDataString(o.TwilioAccountSid)}/Calls.json")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["To"] = to,
                ["From"] = from,
                ["Url"] = twimlUrl,
                ["Method"] = "POST",
                ["Timeout"] = RingTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{o.TwilioAccountSid}:{o.TwilioAuthToken}")));

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Twilio refused the call ({(int)response.StatusCode}).", null, response.StatusCode);

        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("sid", out var sid) && sid.GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("Twilio's response had no call sid.");
    }
}
