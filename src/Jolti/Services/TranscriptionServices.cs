using System.Text.RegularExpressions;
using Jolti.Core;

namespace Jolti.Services;

/// <summary>Deliberately does not recognize speech. Replace this DI registration with local Whisper.</summary>
public sealed class FakeTranscriptionService : ITranscriptionService
{
    public async Task<string> TranscribeAsync(byte[] wavAudio, CancellationToken cancellationToken)
    {
        if (wavAudio.Length <= 44) throw new InvalidOperationException("No audio captured. Hold the hotkey longer and check your microphone.");
        await Task.Delay(600, cancellationToken);
        return "um this is a jolti test transcript";
    }
}

public sealed class TextCleanupService : ITextCleanupService
{
    public string Clean(string text)
    {
        // Only remove standalone hesitation tokens, not fragments such as um.example
        // or identifier names. Leave ambiguous phrases and intentional emphasis alone.
        var cleaned = Regex.Replace(text, @"(?<!\S)(?:um|uh|erm)(?=$|[\s,!?;:]|\.(?=\s|$))[ \t]*,?", "", RegexOptions.IgnoreCase);
        if (cleaned != text && Regex.IsMatch(cleaned, @"^[\s,.!?;:]*$")) return "";
        // A comma-marked restart at a sentence boundary is more likely to be a
        // stutter than an intentional repetition. Do not collapse arbitrary words.
        cleaned = Regex.Replace(cleaned, @"(^|[.!?]\s+)(I|we|you|he|she|they),\s+\2\b", "$1$2", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        cleaned = Regex.Replace(cleaned, @"\s+([,.!?;:])", "$1");
        cleaned = Regex.Replace(cleaned, @"\bi\b", "I");
        cleaned = Regex.Replace(cleaned, @"(^|[.!?]\s+)(\p{L})", m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
        if (cleaned.Length > 0 && !".!?".Contains(cleaned[^1])) cleaned += ".";
        return cleaned;
    }
}
