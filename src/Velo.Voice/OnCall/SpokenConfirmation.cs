using System.Text.RegularExpressions;

namespace Velo.Voice.OnCall;

public enum ConfirmationAnswer { Yes, No, Unclear }

/// <summary>
/// Reads a spoken answer to a yes-or-no question. Deterministic on purpose: anything that writes to
/// Azure DevOps runs only on a clear yes, never on a model's reading of the caller's words.
/// A mix of yes and no words ("yes, I mean no") counts as unclear.
/// </summary>
public static partial class SpokenConfirmation
{
    private static readonly HashSet<string> YesWords =
        ["yes", "yeah", "yep", "yup", "sure", "affirmative", "correct", "please", "ok", "okay"];

    private static readonly string[] YesPhrases = ["go ahead", "do it", "open it", "please do"];

    private static readonly HashSet<string> NoWords =
        ["no", "nope", "nah", "don't", "dont", "not", "cancel", "stop", "negative", "wait", "hold"];

    public static ConfirmationAnswer Classify(string? spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken)) return ConfirmationAnswer.Unclear;
        var text = spoken.ToLowerInvariant().Replace('’', '\'');
        var words = WordPattern().Matches(text).Select(m => m.Value).ToList();

        var hasNo = words.Any(NoWords.Contains) || text.Contains("do not");
        var hasYes = words.Any(YesWords.Contains) || YesPhrases.Any(text.Contains);

        if (hasYes && !hasNo) return ConfirmationAnswer.Yes;
        if (hasNo && !hasYes) return ConfirmationAnswer.No;
        return ConfirmationAnswer.Unclear;
    }

    /// <summary>True when the caller asks, unprompted, for an incident to be opened.</summary>
    public static bool AsksToOpenIncident(string? spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken)) return false;
        return OpenIncidentPattern().IsMatch(spoken.ToLowerInvariant());
    }

    [GeneratedRegex(@"[a-z']+")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\b(open|create|file|raise|log)\b.{0,20}\b(incident|work item|bug)\b")]
    private static partial Regex OpenIncidentPattern();
}
