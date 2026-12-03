using System.Text;
using System.Text.RegularExpressions;

namespace Translate.Core;

public enum HomeAction { Hidden, Manual, Automatic, LongText, ChooseDirection }
public sealed record HomeQuery(string Text, HomeAction Action, TargetLanguage? Target);

public static partial class InputPolicy
{
    // Count Unicode scalars, not UTF-16 code units. This is a preview budget,
    // independent of a translation provider's own request limit.
    public const int PreviewLimit = 300;
    public static HomeQuery Inspect(string? input, bool automatic, bool shortcut)
    {
        string text = input ?? "";
        var command = text.Trim();
        if (command.Length == 0 || command.Equals("tr", StringComparison.OrdinalIgnoreCase)
            || command.Equals("translate", StringComparison.OrdinalIgnoreCase) || command == "翻译")
            return new(text, HomeAction.Hidden, null);
        bool explicitQuery = shortcut && text.TrimStart().StartsWith("tr ", StringComparison.OrdinalIgnoreCase);
        if (explicitQuery) text = text.TrimStart()[3..].TrimStart();
        if (string.IsNullOrWhiteSpace(text) || IsNonText(text.Trim())) return new(text, HomeAction.Hidden, null);
        var target = Detect(text);
        if (text.EnumerateRunes().Take(PreviewLimit + 1).Count() > PreviewLimit || text.Count(c => c == '\n') > 2)
            return new(text, HomeAction.LongText, target);
        if (target is null) return new(text, HomeAction.ChooseDirection, null);
        return new(text, automatic || explicitQuery ? HomeAction.Automatic : HomeAction.Manual, target);
    }

    private static bool IsNonText(string text)
    {
        var candidate = text.Trim('"');
        if (!candidate.Contains('\n') && (candidate.StartsWith(@"\\") || candidate.StartsWith("~/")
            || candidate.StartsWith('/') || DrivePath().IsMatch(candidate))) return true;
        if (!candidate.Any(char.IsWhiteSpace) && (candidate.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && (uri.Scheme is "https" or "http" or "file" or "mailto"))) return true;
        return !candidate.EnumerateRunes().Any(Rune.IsLetter);
    }

    // Returns the target, never guesses a third language. Manual overrides are handled by the caller.
    public static TargetLanguage? Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || IsNonText(text.Trim())) return null;
        string clean = Noise().Replace(text, " ");
        var parts = clean.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var directions = parts.Select(DetectLine).Where(x => x.HasValue).Distinct().ToArray();
        if (directions.Length > 1) return null;
        return DetectLine(clean);
    }

    private static TargetLanguage? DetectLine(string text)
    {
        int han = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int c = rune.Value;
            if (c is >= 0x3040 and <= 0x30ff or >= 0xac00 and <= 0xd7a3) return null;
            if (c is >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0x20000 and <= 0x323af) han++;
        }
        var words = EnglishWords().Matches(text).Select(m => m.Value).ToArray();
        if (han == 0) return words.Length > 0 ? TargetLanguage.SimplifiedChinese : null;
        if (words.Length == 0) return TargetLanguage.English;
        int prose = words.Count(w => !w.Contains('_') && !w.Any(char.IsDigit) &&
            (w.Length < 2 || !w.All(char.IsUpper)));
        if (prose == 0) return TargetLanguage.English;
        if (EnglishLead().IsMatch(text) && prose >= 2 && han <= prose * 2) return TargetLanguage.SimplifiedChinese;
        if (han >= prose * 2) return TargetLanguage.English;
        if (prose >= han + 1) return TargetLanguage.SimplifiedChinese;
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")] private static partial Regex DrivePath();
    [GeneratedRegex("""\x60[^\x60\r\n]*\x60|https?://[^\s]+""", RegexOptions.IgnoreCase)] private static partial Regex Noise();
    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9_'-]*")] private static partial Regex EnglishWords();
    [GeneratedRegex(@"^\s*(what|where|why|when|how|does|do|is|are|can|could|please|the|this|that|we|they|i)\b", RegexOptions.IgnoreCase)] private static partial Regex EnglishLead();
}
