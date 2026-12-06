using System.Security.Cryptography;
using System.Text;

namespace Velo.Voice;

/// <summary>
/// Validates the X-Twilio-Signature header.
/// Twilio signs HMAC-SHA1(authToken, url + concat(sorted(key + value) for each POST form field)), base64-encoded.
/// For a ConversationRelay WebSocket upgrade the URL is the wss:// URL from the TwiML and there are no params.
/// See https://www.twilio.com/docs/usage/webhooks/webhooks-security
/// </summary>
public static class TwilioRequestValidator
{
    public static string ComputeSignature(string authToken, string url, IEnumerable<KeyValuePair<string, string>>? formParams = null)
    {
        var data = new StringBuilder(url);
        if (formParams is not null)
        {
            foreach (var (key, value) in formParams.OrderBy(p => p.Key, StringComparer.Ordinal))
                data.Append(key).Append(value);
        }

        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(data.ToString())));
    }

    public static bool IsValid(string authToken, string url, string? signature, IEnumerable<KeyValuePair<string, string>>? formParams = null)
    {
        if (string.IsNullOrEmpty(authToken) || string.IsNullOrEmpty(signature)) return false;

        var expected = Encoding.UTF8.GetBytes(ComputeSignature(authToken, url, formParams));
        var actual = Encoding.UTF8.GetBytes(signature);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
