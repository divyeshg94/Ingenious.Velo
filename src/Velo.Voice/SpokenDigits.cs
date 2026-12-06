using System.Text;

namespace Velo.Voice;

/// <summary>Turns a spoken PIN ("one two three four", "1, 2, 3, 4", "oh five") into digits.</summary>
internal static class SpokenDigits
{
    private static readonly Dictionary<string, char> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = '0', ["oh"] = '0', ["o"] = '0',
        ["one"] = '1', ["two"] = '2', ["three"] = '3', ["four"] = '4', ["five"] = '5',
        ["six"] = '6', ["seven"] = '7', ["eight"] = '8', ["nine"] = '9',
    };

    public static string Extract(string speech, int maxDigits = 16)
    {
        // Speech-to-text may return "1-2-3-4", "1, 2, 3, 4" or words; treat any non-alphanumeric as a gap.
        var spaced = new string(speech.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray());
        var digits = new StringBuilder();

        foreach (var token in spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.All(char.IsAsciiDigit)) digits.Append(token);
            else if (Words.TryGetValue(token, out var d)) digits.Append(d);
        }

        return digits.Length > maxDigits ? digits.ToString(0, maxDigits) : digits.ToString();
    }
}
