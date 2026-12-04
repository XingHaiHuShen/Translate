using System.Text;

namespace Translate.Core;

/// <summary>Senses stay in dictionary order, with the source's part-of-speech and usage labels.</summary>
public sealed record WordEntry(IReadOnlyList<string> Senses, string Source);

/// <summary>Exact offline lookup of one lexical entry, independent of the configured translation engines.</summary>
public static class WordDictionary
{
    private const string EnglishSource = "内置英汉词库"; // Use only when a hand-built or newer index has no known attribution tag.
    private const string ChineseSource = "CC-CEDICT 汉英词典";
    private static readonly Lazy<WordDictionaryIndex?> English = new(() => Open("words-en-zh.tsv.gz"));
    private static readonly Lazy<WordDictionaryIndex?> Chinese = new(() => Open("words-zh-en.tsv.gz"));

    public static WordEntry? Lookup(string? text, TargetLanguage target) =>
        Lookup(text, target, static t => t == TargetLanguage.English ? Chinese.Value : English.Value);

    internal static WordEntry? Lookup(string? text, TargetLanguage target, Func<TargetLanguage,WordDictionaryIndex?> getIndex)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var key = text.Trim();
        if (target == TargetLanguage.English)
        {
            // Whole dictionary headword only. Never split Chinese at punctuation or attempt segmentation.
            foreach (var rune in key.EnumerateRunes()) if (!IsHan(rune.Value)) return null;
            return getIndex(target)?.Find(key, ChineseSource);
        }
        if (target != TargetLanguage.SimplifiedChinese) return null;
        // Accept typographic apostrophes and word hyphens, but not quotes bracketing a word or a sentence dash.
        key = key.Replace('\u2019', '\'').Replace('\u02bc', '\'').Replace('\u2010', '-').Replace('\u2011', '-');
        try { if (!key.IsNormalized(NormalizationForm.FormC)) key = key.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return null; } // malformed UTF-16 input
        bool separator = true;
        int letters = 0;
        bool titleCase = key.Length != 0 && char.IsUpper(key[0]);
        foreach (var c in key)
        {
            if (IsLatinLetter(c))
            {
                if (letters != 0 && !char.IsLower(c)) titleCase = false;
                letters++; separator = false;
            }
            else if (char.IsAsciiDigit(c)) separator = false; // e.g. COVID-19, still requires an exact headword
            else if (!separator && c is '-' or '\'') separator = true;
            else return null;
        }
        if (letters == 0 || separator) return null;
        var index = getIndex(target);
        if (index == null) return null;
        // "Polish" before "polish". "US", "us" and "iOS" are independent exact keys.
        return index.Find(key, EnglishSource, tagged: true)
            ?? (titleCase && letters > 1 ? index.Find(key.ToLowerInvariant(), EnglishSource, tagged: true) : null);
    }

    private static bool IsLatinLetter(char c) => char.IsAsciiLetter(c) ||
        (c is >= '\u00c0' and <= '\u024f' or >= '\u1e00' and <= '\u1eff' or >= '\u2c60' and <= '\u2c7f' or >= '\ua720' and <= '\ua7ff') && char.IsLetter(c);

    private static bool IsHan(int c) => c is 0x3007 or >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff
        or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x2ee5f or >= 0x2f800 and <= 0x2fa1f or >= 0x30000 and <= 0x3347f;

    private static WordDictionaryIndex? Open(string name)
    {
        using var data = typeof(WordDictionary).Assembly.GetManifestResourceStream("Translate.Core.WordData." + name);
        if (data == null) return null;
        try { return WordDictionaryIndex.ReadGzip(data); }
        catch (InvalidDataException) { return null; }
        catch (IOException) { return null; }
    }
}
