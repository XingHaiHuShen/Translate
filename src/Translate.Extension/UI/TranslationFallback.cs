using System.Globalization;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace Translate.Extension;

internal sealed partial class TranslationFallback : FallbackCommandItem
{
    internal const string FallbackId = "translate.home.preview";
    private readonly object _gate = new();
    private readonly ITranslateUiRuntime _runtime;
    private readonly NoOpCommand _wait = new();
    private UiHomeQuery? _query;
    private TranslationSession? _session;
    private TranslationPage? _page;

    internal TranslationFallback(ITranslateUiRuntime runtime) : base("中英翻译", FallbackId)
    {
        _runtime = runtime; Icon = new IconInfo("\uE775"); Hide();
    }

    public override void UpdateQuery(string query)
    {
        lock (_gate)
        {
            var next = _runtime.InspectHome(query);
            if (_query == next) return;
            Release(); _query = next;
            if (next.Mode == UiHomeMode.Hidden) { Hide(); return; }
            Attach(next.Text, next.Target, false);
            if (next.Mode == UiHomeMode.Automatic && next.Target.HasValue) _session!.Begin(600);
            else Render();
        }
    }

    internal void Reset()
    {
        lock (_gate) { Release(); _query = null; Hide(); }
    }

    private void Release()
    {
        if (_session is not null) { _session.Changed -= Render; _session.Cancel(); }
        _session = null; _page = null;
    }

    private void Hide()
    {
        Command = _wait; Title = ""; Subtitle = ""; MoreCommands = [];
    }

    private void Attach(string text, UiTarget? target, bool explicitDirection)
    {
        _session = new TranslationSession(_runtime, text, target);
        _session.Changed += Render;
        _page = new TranslationPage(_runtime, _session, explicitDirection);
    }

    private UiAction Guard(string label, TranslationSession session, Func<ICommandResult> action)
        => new(label, () => { lock (_gate) return ReferenceEquals(_session, session) ? action() : CommandResult.KeepOpen(); });

    private CommandContextItem Direction(TranslationSession session, UiTarget target)
    {
        string label = target == UiTarget.English ? "译成英文" : "译成简体中文";
        return new CommandContextItem(Guard(label, session, () =>
        {
            var old = session.Read();
            Release(); Attach(old.Text, target, true);
            _session!.Begin();
            return CommandResult.KeepOpen();
        }));
    }

    // Limit each entry separately so a long first definition cannot hide the next meaning.
    private static string PreviewSenses(IReadOnlyList<string> senses)
    {
        var visible = senses.Select(sense =>
        {
            var text = string.Join(" ", sense.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            // Keep full labels and synonym groups in the editor and on the clipboard.
            int label = text.IndexOf(" · ", StringComparison.Ordinal);
            if (label > 0 && text[..label] is "名词" or "动词" or "形容词" or "副词" or "代词" or "介词" or "连词" or "冠词" or "感叹词" or "数词")
            {
                text = text[(label + 3)..];
                int synonym = text.IndexOf('、');
                if (senses.Count > 1 && synonym > 0 && text.AsSpan(0, synonym).IndexOfAny('（', '(') < 0)
                    text = text[..synonym];
            }
            int dot = text.IndexOf('.');
            if (dot is > 0 and <= 6 && text[..dot] is "n" or "v" or "vt" or "vi" or "adj" or "a" or "adv" or "ad" or "prep" or "pron" or "conj" or "art" or "int" or "interj" or "num" or "aux" or "abbr")
            {
                var gloss = text[(dot + 1)..].TrimStart();
                if (gloss.Length > 0) text = gloss;
            }
            var graphemes = StringInfo.ParseCombiningCharacters(text);
            int limit = senses.Count == 1 ? 44 : 18;
            return graphemes.Length <= limit ? text : text[..graphemes[limit]] + "…";
        }).Distinct(StringComparer.Ordinal).Take(3).ToArray();
        var preview = string.Join(" · ", visible);
        return senses.Count > visible.Length ? $"{preview} …（共 {senses.Count} 条）" : preview;
    }

    private void Render()
    {
        lock (_gate)
        {
            var session = _session;
            if (session is null || _query is null || _page is null) return;
            var s = session.Read();
            var page = _page;
            List<IContextItem> more = [new CommandContextItem(page) { Title = "查看全文" }];
            if (s.Busy)
            {
                Command = _wait; Title = "正在翻译…"; Subtitle = "选中译文后回车复制";
                more.Add(new CommandContextItem(Guard("取消翻译", session, () => { session.Cancel(); return CommandResult.KeepOpen(); })));
            }
            else if (s.Result is { } result)
            {
                var senses = result.Senses is { Count: > 0 };
                Command = Guard(senses ? "复制释义" : "复制译文", session, () =>
                {
                    var now = session.Read();
                    return !now.Busy && ReferenceEquals(now.Result, result) ? _runtime.Copy(result.Text) : CommandResult.KeepOpen();
                });
                Title = senses ? PreviewSenses(result.Senses!) : result.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? result.Text;
                Subtitle = UiText.Direction(s.Target!.Value) + " · " + result.Source
                    + (s.Message.Length == 0 ? "" : " · " + s.Message);
                foreach (var other in _runtime.AvailableEngines.Where(e => e.Id != result.EngineId))
                {
                    more.Add(new CommandContextItem(Guard($"用{other.Name}重译", session, () =>
                    {
                        if (!session.Read().Busy && ReferenceEquals(session.Read().Result, result)) session.Begin(selectedEngine: other);
                        return CommandResult.KeepOpen();
                    })));
                }
            }
            else if (_query.Mode == UiHomeMode.LongText)
            {
                Command = page; Title = "查看全文"; Subtitle = "确认后才发送长文";
            }
            else if (s.Target is null)
            {
                Command = page; Title = "选择翻译方向"; Subtitle = "在「更多」中选目标语言";
            }
            else
            {
                Command = Guard("翻译", session, () => { if (session.Read().Result is null) session.Begin(); return CommandResult.KeepOpen(); });
                Title = s.Message.Length == 0 ? "翻译此文本" : "重试翻译";
                Subtitle = s.Message.Length == 0 ? "选中后回车翻译" : s.Message;
            }
            if (_query.Mode != UiHomeMode.LongText && !s.Busy)
            {
                if (s.Target != UiTarget.English) more.Add(Direction(session, UiTarget.English));
                if (s.Target != UiTarget.SimplifiedChinese) more.Add(Direction(session, UiTarget.SimplifiedChinese));
            }
            more.Add(new CommandContextItem(_runtime.CreateSettingsPage()) { Title = "翻译设置" });
            MoreCommands = [.. more];
        }
    }
}
