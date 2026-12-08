using System.Text.RegularExpressions;

namespace Velo.Voice.OnCall;

public enum ConfirmationAnswer { Yes, No, Unclear }

/// <summary>
/// Reads a spoken answer to a yes-or-no question. Deterministic on purpose: anything that writes to
/// Azure DevOps runs only on a clear yes, never on a model's reading of the caller's words.
/// <para>
/// Yes is strict: the whole utterance must be a short affirmative made only of known words
/// ("yes", "yeah, go ahead", "okay, please do"). A question, a request for something else
/// ("please explain what failed"), any negation ("I wouldn't do it") or a mix of yes and no
/// is never a yes. No is looser, since a no writes nothing.
/// </para>
/// </summary>
public static partial class SpokenConfirmation
{
    private const int MaxAffirmativeWords = 8;

    private static readonly HashSet<string> CoreYesWords =
        ["yes", "yeah", "yep", "yup", "sure", "affirmative", "correct", "ok", "okay", "please", "absolutely", "definitely", "alright"];

    private static readonly string[] YesPhrases =
        ["go ahead", "do it", "open it", "open one", "please do", "sounds good", "of course", "all right", "that's fine"];

    /// <summary>Every word allowed in a yes. Anything else means the caller said more than yes.</summary>
    private static readonly HashSet<string> AffirmativeVocabulary =
    [
        .. CoreYesWords,
        "go", "ahead", "do", "it", "open", "one", "sounds", "good", "great", "fine", "that's", "of", "course", "all", "right",
        "thanks", "thank", "you", "um", "uh", "oh", "well", "velo", "the", "an", "a", "incident",
    ];

    private static readonly HashSet<string> NoWords =
        ["no", "nope", "nah", "not", "never", "cancel", "stop", "negative", "wait", "hold", "later"];

    private static readonly HashSet<string> QuestionStarts =
        ["are", "is", "was", "what", "why", "how", "when", "who", "whose", "which", "where", "can", "could", "should", "would", "will", "does", "did"];

    private static readonly HashSet<string> Pronouns = ["you", "i", "we", "they"];

    private static readonly string[] UnsurePhrases = ["not sure", "don't know", "no idea", "dunno", "unsure"];

    /// <param name="spoken">What the caller said.</param>
    /// <param name="echoWords">
    /// Words that only repeat the question back ("yes, roll back", "yes, call Dana"). They may appear in a
    /// yes, but never make one on their own: a yes word is still required.
    /// </param>
    public static ConfirmationAnswer Classify(string? spoken, IReadOnlyCollection<string>? echoWords = null)
    {
        if (string.IsNullOrWhiteSpace(spoken)) return ConfirmationAnswer.Unclear;
        var text = spoken.ToLowerInvariant().Replace('’', '\'');
        var words = WordPattern().Matches(text).Select(m => m.Value.Trim('\'')).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return ConfirmationAnswer.Unclear;

        var joined = " " + string.Join(' ', words) + " ";

        // Questions and "I'm not sure" are never an answer.
        if (text.Contains('?') || IsQuestion(words) || UnsurePhrases.Any(p => joined.Contains($" {p} ")))
            return ConfirmationAnswer.Unclear;

        var negated = words.Any(IsNegation) || joined.Contains(" do not ");
        var affirmative = words.Count <= MaxAffirmativeWords
                          && words.All(w => AffirmativeVocabulary.Contains(w) || echoWords?.Contains(w) == true)
                          && (words.Any(CoreYesWords.Contains) || YesPhrases.Any(p => joined.Contains($" {p} ")));

        if (affirmative && !negated) return ConfirmationAnswer.Yes;
        if (negated && !words.Any(CoreYesWords.Contains)) return ConfirmationAnswer.No;
        return ConfirmationAnswer.Unclear;
    }

    /// <summary>True when the caller asks, unprompted, for an incident to be opened.</summary>
    public static bool AsksToOpenIncident(string? spoken)
    {
        if (string.IsNullOrWhiteSpace(spoken)) return false;
        return OpenIncidentPattern().IsMatch(spoken.ToLowerInvariant());
    }

    private static bool IsNegation(string word) =>
        NoWords.Contains(word) || word.EndsWith("n't", StringComparison.Ordinal)
        || word is "dont" or "cant" or "wont" or "wouldnt" or "shouldnt" or "isnt" or "didnt" or "doesnt";

    private static bool IsQuestion(List<string> words) =>
        QuestionStarts.Contains(words[0])
        || (words[0] == "do" && words.Count > 1 && Pronouns.Contains(words[1]));

    [GeneratedRegex(@"[a-z']+")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\b(open|create|file|raise|log)\b.{0,20}\b(incident|work item|bug)\b")]
    private static partial Regex OpenIncidentPattern();
}
