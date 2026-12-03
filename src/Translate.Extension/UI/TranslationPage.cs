using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace Translate.Extension;

/// <summary>The card owns the draft. Only a submitted card can send text to an engine.</summary>
internal sealed partial class TranslationPage : ContentPage
{
    private readonly object _gate = new();
    private readonly ITranslateUiRuntime _runtime;
    private TranslationSession _session;
    private bool _explicitDirection;
    private int _refreshQueued;

    internal TranslationPage(ITranslateUiRuntime runtime, TranslationSession session, bool explicitDirection = false)
    {
        _runtime = runtime; _session = session; _explicitDirection = explicitDirection;
        Title = "中英全文翻译"; Name = "查看全文"; Icon = new IconInfo("\uE775");
        session.Changed += OnChange;
        Commands = [new CommandContextItem(runtime.CreateSettingsPage()) { Title = "翻译设置与测速" }];
    }

    private void OnChange()
    {
        // The real host synchronously fetches GetContent() inside ItemsChanged.
        // Submit may still hold _gate when the session announces its new state.
        // Deliver on another thread so an out-of-process reentrant fetch can finish.
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            try { RaiseItemsChanged(); }
            catch (System.Runtime.InteropServices.COMException) { /* The host/page may already be closed. */ }
        });
    }

    public override IContent[] GetContent()
    {
        lock (_gate)
        {
            var session = _session;
            var s = session.Read();
            List<object> body = [UiCard.Label("原文", true)];
            List<object> actions = [];
            if (s.Busy)
            {
                body.Add(UiCard.Plain(s.Text));
                body.Add(UiCard.Label("正在翻译…"));
                actions.Add(UiCard.Button("cancel", "取消本次请求"));
            }
            else
            {
                body.Add(new { type = "Input.Text", id = "source", label = "输入或粘贴原文", isMultiline = true, value = s.Text, placeholder = "输入英文或简体中文，可以粘贴多段文字。" });
                string value = !_explicitDirection || s.Target is null ? "auto" : s.Target == UiTarget.English ? "en" : "zh";
                body.Add(new { type = "Input.ChoiceSet", id = "direction", label = "目标语言", style = "compact", value,
                    choices = new[] { new { title = "自动判断", value = "auto" }, new { title = "英文", value = "en" }, new { title = "简体中文", value = "zh" } } });
                actions.Add(UiCard.Button("submit", s.Result is null ? "翻译" : "翻译当前原文"));
            }
            if (s.Result is { } result)
            {
                body.Add(UiCard.Label($"译文 · {UiText.Target(s.Target!.Value)} · {result.Source}", true));
                body.Add(UiCard.Plain(result.Text));
                if (!s.Busy) actions.Add(UiCard.Button("copy", "复制完整译文"));
                if (!s.Busy)
                {
                    foreach (var other in _runtime.AvailableEngines.Where(e => e.Id != result.EngineId))
                        actions.Add(UiCard.Button("engine/" + other.Id, $"用{other.Name}重译这一次"));
                }
            }
            if (!string.IsNullOrEmpty(s.Message)) body.Add(UiCard.Plain(s.Message));
            // v0.102's form host handles Action.OpenUrl, while ShellViewModel doesn't handle GoToPage results.
            actions.Add(new { type = "Action.OpenUrl", title = "翻译设置与测速", url = SettingsNavigation.Uri });
            return [new UiCard([.. body], [.. actions], (action, inputs) => Submit(session, action, inputs))];
        }
    }

    private ICommandResult Submit(TranslationSession expected, string action, JsonObject inputs)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_session, expected)) return CommandResult.KeepOpen();
            var s = _session.Read();
            if (action == "cancel") { _session.Cancel(); return CommandResult.KeepOpen(); }
            if (s.Busy) return CommandResult.KeepOpen();
            var text = UiCard.Field(inputs, "source") ?? s.Text;
            var choice = UiCard.Field(inputs, "direction");
            bool force = choice is "zh" or "en" || choice is null && _explicitDirection;
            UiTarget? target = choice switch { "en" => UiTarget.English, "zh" => UiTarget.SimplifiedChinese,
                null when _explicitDirection => s.Target, _ => _runtime.Detect(text) };
            if (action == "copy")
            {
                if (s.Result is not null && s.Text == text && s.Target == target)
                    return _runtime.Copy(s.Result.Text);
                return CommandResult.ShowToast("原文或目标语言已修改，请先翻译当前原文。");
            }
            string? engine = action.StartsWith("engine/", StringComparison.Ordinal) ? action[7..] : null;
            if (action != "submit" && engine is null) return CommandResult.KeepOpen();
            if (string.IsNullOrWhiteSpace(text)) return CommandResult.ShowToast("请输入原文。");
            if (target is null) return CommandResult.ShowToast("请在目标语言中选择英文或简体中文。");
            if (engine is not null && (s.Text != text || target != s.Target || s.Result is null))
                return CommandResult.ShowToast("原文或目标语言已修改，请先翻译当前原文。");
            if (engine is not null && !_runtime.AvailableEngines.Any(e => e.Id == engine))
                return CommandResult.ShowToast("此引擎尚未启用或配置。");
            if (s.Text != text || s.Target != target)
            {
                expected.Changed -= OnChange;
                _session = new TranslationSession(_runtime, text, target);
                _session.Changed += OnChange;
            }
            _explicitDirection = force;
            if (_session.Read().Result is null || engine is not null) _session.Begin(onlyEngineId: engine);
            return CommandResult.KeepOpen();
        }
    }
}
