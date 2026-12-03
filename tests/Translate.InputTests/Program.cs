using Translate.Core;

var cases = new (string Text, bool Auto, bool Shortcut, HomeAction Action, TargetLanguage? Target)[]
{
    ("", true, false, HomeAction.Hidden, null), ("翻译", true, false, HomeAction.Hidden, null),
    ("tr ", false, true, HomeAction.Hidden, null), ("tree", false, true, HomeAction.Manual, TargetLanguage.SimplifiedChinese),
    ("tr 明天见", false, true, HomeAction.Automatic, TargetLanguage.English),
    ("Hello", false, false, HomeAction.Manual, TargetLanguage.SimplifiedChinese),
    ("The meeting starts at nine.", true, false, HomeAction.Automatic, TargetLanguage.SimplifiedChinese),
    ("What does “复习” mean?", true, false, HomeAction.Automatic, TargetLanguage.SimplifiedChinese),
    ("这个 API 支持离线模式吗？", true, false, HomeAction.Automatic, TargetLanguage.English),
    ("Hello.\n请明天联系我。", true, true, HomeAction.ChooseDirection, null),
    (@"C:\Program Files\Secret.txt", true, true, HomeAction.Hidden, null),
    (@"\\server\share", true, false, HomeAction.Hidden, null), ("https://example.org?q=abc", true, true, HomeAction.Hidden, null),
    ("1234?!", true, true, HomeAction.Hidden, null), (new string('中', 301), true, true, HomeAction.LongText, TargetLanguage.English),
};
foreach (var c in cases)
{
    var r = InputPolicy.Inspect(c.Text, c.Auto, c.Shortcut);
    if (r.Action != c.Action || r.Target != c.Target || (c.Text == "tr 明天见" && r.Text != "明天见"))
        throw new Exception($"Query '{c.Text}' => {r}");
}
if (InputPolicy.Detect("翻译") != TargetLanguage.English) throw new Exception("Entry name must translate on the full page");
Console.WriteLine($"{cases.Length + 1} input policy checks passed.");
