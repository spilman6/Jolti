using System.Text.RegularExpressions;
using Jolti.Core;

namespace Jolti.Services;

/// <summary>Conservative, local formatting only; no semantic rewriting or model calls.</summary>
public static class WritingProfile
{
    public static string Apply(string raw, AppSettings settings, ITextCleanupService cleanup,
        IEnumerable<DictionaryEntry> dictionary, IEnumerable<SnippetEntry> snippets)
    {
        var mode = WritingModes.Normalize(settings.WritingMode);
        if (mode == WritingModes.Literal) return raw;
        var prose = WritingModes.UsesProseRules(mode);
        var text = prose && settings.CleanupEnabled ? cleanup.Clean(raw) : raw;
        if (prose && settings.SpokenCommandsEnabled) text = SpokenCommands.Apply(text);
        if (prose && settings.CleanupEnabled)
        {
            if (mode == WritingModes.Professional)
            {
                // Expand only unambiguous common pronoun contractions.
                text = Regex.Replace(text, @"\b(I|you|we|they)['’](m|re|ve|ll)\b", match =>
                {
                    var pronoun = match.Groups[1].Value;
                    var suffix = match.Groups[2].Value.ToLowerInvariant();
                    var isI = pronoun.Equals("I", StringComparison.OrdinalIgnoreCase);
                    if ((suffix == "m" && !isI) || (suffix == "re" && isI)) return match.Value;
                    var word = suffix switch { "m" => "am", "re" => "are", "ve" => "have", _ => "will" };
                    if (match.Value == match.Value.ToUpperInvariant()) word = word.ToUpperInvariant();
                    return pronoun + " " + word;
                }, RegexOptions.IgnoreCase);
            }
            else if (mode == WritingModes.Instructor)
            {
                // Explicit greeting pattern: retain the greeting and add a paragraph break.
                text = Regex.Replace(text, @"^(Hi|Hello|Hey|Good morning|Good afternoon) (everyone|class|students|team|folks),[ \t]+(\p{L})",
                    match => match.Groups[1].Value + " " + match.Groups[2].Value + ",\n\n" + match.Groups[3].Value.ToUpperInvariant(),
                    RegexOptions.IgnoreCase);
            }
        }
        // Keep saved replacements and snippet contents literal. Run these last.
        text = DictionaryCorrections.Apply(text, dictionary);
        return SnippetExpansion.Apply(text, snippets);
    }
}
