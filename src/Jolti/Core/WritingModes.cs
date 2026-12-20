namespace Jolti.Core;

public static class WritingModes
{
    public const string Literal = "Literal";
    public const string Natural = "Natural";
    public const string Professional = "Professional";
    public const string Developer = "Developer";
    public const string Instructor = "Instructor";
    public static IReadOnlyList<string> All { get; } =
        Array.AsReadOnly(new[] { Literal, Natural, Professional, Developer, Instructor });

    public static string Normalize(string? mode) => mode != null && All.Contains(mode) ? mode : Natural;
    public static bool UsesProseRules(string mode) => mode is Natural or Professional or Instructor;
    public static string Describe(string mode) => mode switch
    {
        Literal => "Insert the original transcript, with no cleanup, spoken commands, dictionary or snippets.",
        Developer => "Keep original casing, spacing and punctuation. Dictionary and snippets still apply; spoken commands are off.",
        Professional => "When cleanup is on, use natural cleanup and expand common contractions.",
        Instructor => "When cleanup is on, use natural cleanup and put common class greetings on their own line.",
        _ => "Use optional cleanup, spoken commands, dictionary and snippets as usual."
    };
}
