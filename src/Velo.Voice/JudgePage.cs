using System.Net;
using System.Text;

namespace Velo.Voice;

/// <summary>
/// The public page that tells hackathon judges how to try Velo On-Call. Everything on it is static
/// except the demo number and the two links, which are HTML-encoded, and the links must be https.
/// </summary>
public static class JudgePage
{
    internal static readonly string[] SampleQuestions =
    [
        "How is the team doing on deployments this month?",
        "What's our change failure rate, and is that good?",
        "Which pipeline failed most recently, and why might that be?",
        "How long do pull requests take to get merged?",
        "What should we fix first to get to Elite?",
    ];

    /// <summary>The demo line the page may show, or null when the page shouldn't be served.</summary>
    public static VoiceLine? FindPublicLine(VoiceOptions options)
    {
        var line = options.FindLine(options.JudgePage.PhoneNumber);
        return line is { AllowAnyCaller: true } ? line : null;
    }

    public static string Render(VoiceOptions options, VoiceLine line)
    {
        var number = WebUtility.HtmlEncode(FormatNumber(line.PhoneNumber));
        var tel = WebUtility.HtmlEncode(VoiceOptions.NormalizePhone(line.PhoneNumber));

        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Try Velo On-Call</title>
            <style>
            body{font-family:system-ui,-apple-system,"Segoe UI",sans-serif;max-width:42rem;margin:2rem auto;padding:0 1rem;line-height:1.5;color:#1b1b1f}
            h1{margin-bottom:.25rem}.lead{color:#555;margin-top:0}
            .number{font-size:2rem;font-weight:600;margin:1.5rem 0}.number a{color:#0b57d0;text-decoration:none}
            li{margin:.35rem 0}.note{color:#555;font-size:.9rem}
            @media (prefers-color-scheme:dark){body{background:#131314;color:#e3e3e3}.lead,.note{color:#aaa}.number a{color:#8ab4f8}}
            </style>
            </head>
            <body>
            <h1>Try Velo On-Call</h1>
            <p class="lead">A voice agent for Azure DevOps teams, built on Twilio ConversationRelay and Velo's DORA engine.</p>
            """).Append('\n');

        sb.Append("<p class=\"number\"><a href=\"tel:").Append(tel).Append("\">").Append(number).Append("</a></p>\n");
        sb.Append("""
            <p>Call this number and ask about the demo team's delivery performance in your own words. Velo answers with live
            DORA metrics computed from a sample Azure DevOps organization: deployment frequency, lead time, change failure
            rate, time to restore and rework rate. No PIN is needed on this line, and it only ever sees demo data.</p>
            <h2>Things to ask</h2>
            <ul>
            """).Append('\n');
        foreach (var q in SampleQuestions)
            sb.Append("<li>").Append(WebUtility.HtmlEncode(q)).Append("</li>\n");
        sb.Append("""
            </ul>
            <p>You can interrupt Velo at any time, just as you would a person.</p>
            <h2>When a deployment fails</h2>
            <p>On a real team's line, Velo calls the on-call engineer the moment a production deployment fails in Azure
            Pipelines. After a PIN, it says which pull requests went in since the last good deploy, then asks three
            questions, and does each thing only after a clear spoken yes:</p>
            <ol>
            <li>Open an incident work item in Azure Boards.</li>
            <li>Start the team's rollback pipeline.</li>
            <li>Call the pull request's author and offer to connect them to the engineer.</li>
            </ol>
            <p>Yes and no are read by plain word matching, not by the language model, so a misheard answer never changes
            anything in Azure DevOps.</p>
            """).Append('\n');

        var links = new List<string>();
        if (SafeHttpsUrl(options.JudgePage.VideoUrl) is { } video)
            links.Add($"<a href=\"{WebUtility.HtmlEncode(video)}\">Watch the demo video</a>");
        if (SafeHttpsUrl(options.JudgePage.RepoUrl) is { } repo)
            links.Add($"<a href=\"{WebUtility.HtmlEncode(repo)}\">Read the source code</a>");
        if (links.Count > 0)
            sb.Append("<p>").Append(string.Join(" · ", links)).Append("</p>\n");

        if (options.PublicLineMaxCallsPerDay > 0)
            sb.Append("<p class=\"note\">This line takes up to ").Append(options.PublicLineMaxCallsPerDay)
              .Append(" calls a day. If it's busy, please try again tomorrow.</p>\n");

        sb.Append("</body>\n</html>\n");
        return sb.ToString();
    }

    /// <summary>"+15551234567" becomes "+1 (555) 123-4567"; other numbers are shown as configured.</summary>
    internal static string FormatNumber(string phone)
    {
        var n = VoiceOptions.NormalizePhone(phone);
        return n.Length == 12 && n.StartsWith("+1", StringComparison.Ordinal)
            ? $"+1 ({n[2..5]}) {n[5..8]}-{n[8..]}"
            : phone.Trim();
    }

    internal static string? SafeHttpsUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
}
