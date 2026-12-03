using System.Text.RegularExpressions;

namespace Translate.Core;

internal static partial class ResultIntegrity
{
    internal static void Check(string source, string translation)
    {
        // Verify structural evidence that both engines can preserve; never reject an unchanged proper name.
        if (ParagraphCount(translation) < ParagraphCount(source))
            throw new ProviderFailure(Problem.Invalid, "译文缺少原文的段落分隔。");
        var cursor = 0;
        foreach (Match match in Formulas().Matches(source))
        {
            int position = translation.IndexOf(match.Value, cursor, StringComparison.Ordinal);
            if (position < 0) throw new ProviderFailure(Problem.Invalid, "译文未完整保留原文中的公式。");
            cursor = position + match.Length;
        }
    }

    private static int ParagraphCount(string text)
    {
        bool active = false;
        int count = 0;
        foreach (var row in text.AsSpan().EnumerateLines())
        {
            if (row.IsWhiteSpace()) active = false;
            else if (!active) { active = true; count++; }
        }
        return count;
    }

    // Recognize conventional TeX delimiters. Skip escaped currency signs and unmatched dollar signs.
    [GeneratedRegex(@"(?<!\\)(?:\$\$[^$]+\$\$|\\\((?:(?!\\\))[\s\S])+?\\\)|\\\[(?:(?!\\\])[\s\S])+?\\\]|\$(?![\s$])[^$\r\n]*?(?<![\s\\])\$(?![\d$]))", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex Formulas();
}
