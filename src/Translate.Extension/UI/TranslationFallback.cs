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

    private void Render()
    {
        lock (_gate)
        {
            var session = _session;
            if (session is null || _query is null || _page is null) return;
            var s = session.Read();
            var page = _page;
            List<IContextItem> more = [new CommandContextItem(page) { Title = "查看全文或编辑原文" }];
            if (s.Busy)
            {
                Command = _wait; Title = "正在翻译…"; Subtitle = "完成后选中译文，按回车复制";
                more.Add(new CommandContextItem(Guard("取消本次翻译", session, () => { session.Cancel(); return CommandResult.KeepOpen(); })));
            }
            else if (s.Result is { } result)
            {
                Command = Guard("复制完整译文", session, () =>
                {
                    var now = session.Read();
                    return !now.Busy && ReferenceEquals(now.Result, result) ? _runtime.Copy(result.Text) : CommandResult.KeepOpen();
                });
                Title = result.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? result.Text;
                Subtitle = UiText.Direction(s.Target!.Value) + " · " + result.Source
                    + (s.Message.Length == 0 ? "" : " · " + s.Message);
                foreach (var other in _runtime.AvailableEngines.Where(e => e.Id != result.EngineId))
                {
                    string id = other.Id;
                    more.Add(new CommandContextItem(Guard($"用{other.Name}重译这一次", session, () =>
                    {
                        if (!session.Read().Busy && ReferenceEquals(session.Read().Result, result)) session.Begin(onlyEngineId: id);
                        return CommandResult.KeepOpen();
                    })));
                }
            }
            else if (_query.Mode == UiHomeMode.LongText)
            {
                Command = page; Title = "查看全文并翻译"; Subtitle = "长文仅在全文页确认后发送";
            }
            else if (s.Target is null)
            {
                Command = page; Title = "选择翻译方向"; Subtitle = "可在更多操作里选择译成英文或简体中文";
            }
            else
            {
                Command = Guard("翻译", session, () => { if (session.Read().Result is null) session.Begin(); return CommandResult.KeepOpen(); });
                Title = s.Message.Length == 0 ? "翻译这段文字" : "重新翻译这段文字";
                Subtitle = s.Message.Length == 0 ? "选中后按回车发送" : s.Message;
            }
            if (_query.Mode != UiHomeMode.LongText && !s.Busy)
            {
                if (s.Target != UiTarget.English) more.Add(Direction(session, UiTarget.English));
                if (s.Target != UiTarget.SimplifiedChinese) more.Add(Direction(session, UiTarget.SimplifiedChinese));
            }
            more.Add(new CommandContextItem(_runtime.CreateSettingsPage()) { Title = "翻译设置与测速" });
            MoreCommands = [.. more];
        }
    }
}
