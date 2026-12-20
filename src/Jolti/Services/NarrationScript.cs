using System.Text.RegularExpressions;
using Jolti.Core;

namespace Jolti.Services;

/// <summary>Splits scripts for Chatterbox, which handles short passages best, and estimates timing.</summary>
public static partial class NarrationScript
{
    public const int MaxSegmentLength = 280;
    private const double CharactersPerSecond = 17;
    private const double SentencePause = 0.25, ParagraphPause = 0.6, ClausePause = 0.1;

    [GeneratedRegex(@"(?<=[.!?…][""'”’)\]]*)\s+")] private static partial Regex SentenceEnd();
    [GeneratedRegex(@"(?:^|[\s(""“])(?:Mr|Mrs|Ms|Dr|Prof|Sr|Jr|St|vs|etc|e\.g|i\.e|No|Inc|Ltd|Co|[A-Z])\.$")] private static partial Regex Abbreviation();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();

    public static IReadOnlyList<ScriptSegment> Split(string script)
    {
        var result = new List<ScriptSegment>();
        foreach (var line in script.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var paragraph = Whitespace().Replace(line, " ").Trim();
            if (!paragraph.Any(char.IsLetterOrDigit)) continue;
            var current = "";
            foreach (var sentence in Sentences(paragraph))
            {
                if (current.Length > 0 && current.Length + 1 + sentence.Length > MaxSegmentLength)
                {
                    result.Add(new(current, SentencePause));
                    current = "";
                }
                current = current.Length == 0 ? sentence : current + " " + sentence;
                while (current.Length > MaxSegmentLength)
                {
                    var cut = ClauseBreak(current);
                    result.Add(new(current[..cut].TrimEnd(), ClausePause));
                    current = current[cut..].TrimStart();
                }
            }
            if (current.Any(char.IsLetterOrDigit)) result.Add(new(current, ParagraphPause));
            else if (result.Count > 0) result[^1] = result[^1] with { PauseAfter = ParagraphPause };
        }
        if (result.Count > 0) result[^1] = result[^1] with { PauseAfter = 0 };
        return result;
    }

    private static IEnumerable<string> Sentences(string paragraph)
    {
        var pending = "";
        foreach (var part in SentenceEnd().Split(paragraph))
        {
            pending = pending.Length == 0 ? part : pending + " " + part;
            if (Abbreviation().IsMatch(pending)) continue;
            yield return pending;
            pending = "";
        }
        if (pending.Length > 0) yield return pending;
    }

    private static int ClauseBreak(string text)
    {
        // Prefer a clause break in the second half, then a word break, then a hard cut.
        var clause = text.LastIndexOfAny([',', ';', ':', '—', '–'], MaxSegmentLength - 1, MaxSegmentLength / 2);
        if (clause > 0) return clause + 1;
        var space = text.LastIndexOf(' ', MaxSegmentLength - 1);
        if (space > 0) return space;
        return char.IsHighSurrogate(text[MaxSegmentLength - 1]) ? MaxSegmentLength - 1 : MaxSegmentLength;
    }

    public static int CountWords(string script) => Whitespace().Split(script).Count(x => x.Any(char.IsLetterOrDigit));
    public static double NarrationSeconds(IEnumerable<ScriptSegment> segments) => segments.Sum(x => x.Text.Length / CharactersPerSecond + x.PauseAfter);

    /// <summary>Rough CPU time once the model is loaded, based on benchmarks on this project's test PC.</summary>
    public static double GenerationSeconds(IEnumerable<ScriptSegment> segments, string engine)
    {
        var (perSegment, perSecond) = engine == VoiceEngines.Standard ? (28d, 9d) : (8d, 3.6d);
        return segments.Sum(x => perSegment + perSecond * x.Text.Length / CharactersPerSecond);
    }

    public static string Describe(double seconds) => seconds < 60
        ? $"{Math.Max(1, Math.Round(seconds)):0} sec"
        : seconds < 3600 ? $"{(int)(seconds / 60)} min {seconds % 60:00} sec" : $"{(int)(seconds / 3600)} hr {(int)(seconds % 3600 / 60)} min";
}
