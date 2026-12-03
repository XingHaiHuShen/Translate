using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Translate.Core;

namespace Translate.Extension;

/// <summary>Shown directly inside Settings → Extensions → Translate.</summary>
public sealed partial class EmbeddedSettingsPage : ContentPage
{
    private enum Section { Home, Baidu, Ai, Test }
    private readonly object _gate = new();
    private readonly TranslationService _service;
    private readonly SettingsStore _store;
    private readonly UiCard _navigation;
    private readonly SettingsNotice _notice = new();
    private UiCard? _editor;
    private Section _section;
    private int _generation;
    private bool _testing = false;
    private string _report = "";
    private int _refreshQueued;

    public EmbeddedSettingsPage(TranslationService service) : this(service, ConfigurationStore.Current) { }

    internal EmbeddedSettingsPage(TranslationService service, SettingsStore store)
    {
        _service = service;
        _store = store;
        Id = "translate.settings"; Name = "翻译设置与测速"; Title = Name;
        Icon = new IconInfo("\uE713");
        _navigation = new UiCard(
            [UiCard.Label("Translate 设置", true), UiCard.Label("选择设置分组。切换分组前，请先保存当前修改。")],
            [UiCard.Button("home", "首页与顺序"), UiCard.Button("baidu", "百度"), UiCard.Button("ai", "AI 翻译"), UiCard.Button("test", "引擎测速")],
            (action, _) =>
            {
                var target = action switch { "home" => Section.Home, "baidu" => Section.Baidu, "ai" => Section.Ai, "test" => Section.Test, _ => (Section?)null };
                if (target is null) return CommandResult.KeepOpen();
                lock (_gate)
                {
                    if (target == _section) return CommandResult.KeepOpen();
                    _section = target.Value;
                    _notice.Set(""); Invalidate();
                }
                return CommandResult.KeepOpen();
            }, version: "1.5");
    }

    public override IContent[] GetContent()
    {
        lock (_gate)
        {
            _editor ??= BuildEditor(_section, _generation, _store.Load());
            return [_navigation, _notice, _editor];
        }
    }

    // The host fetches content synchronously in response to ItemsChanged.
    // Never issue that COM callback on a thread holding _gate.
    private void Invalidate()
    {
        _editor = null; _generation++;
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            try { RaiseItemsChanged(); }
            catch (System.Runtime.InteropServices.COMException) { }
        });
    }

    private UiCard BuildEditor(Section section, int generation, ExtensionConfig config)
    {
        var e = config.Engines;
        List<object> body = []; List<object> actions = [];
        string keyId = "newKey" + generation;
        if (_store.LoadWarning is { } warning) body.Add(UiCard.Plain(warning));
        switch (section)
        {
            case Section.Home:
                body.Add(Heading("首页与引擎顺序"));
                body.Add(Choice("mode", "普通首页搜索词", config.AutoPreview ? "auto" : "manual", ("manual", "仅在选择后翻译"), ("auto", "停顿后自动预览")));
                body.Add(UiCard.Label("自动预览会把停顿后的普通搜索词发送给翻译服务，即使你没有选中翻译行。"));
                body.Add(Toggle("shortcut", "允许 tr 空格 原文 直接预览", config.ShortcutEnabled));
                body.Add(UiCard.Label("例如 tr 明天见。开启后，手动模式下也会发送这类明确带前缀的原文。"));
                body.Add(Choice("order", "引擎顺序", e.AiFirst ? "ai" : "baidu", ("baidu", "先百度，再 AI"), ("ai", "先 AI，再百度")));
                body.Add(UiCard.Label("首选服务失败时，另一家已配置且启用的服务也可能收到相同原文。"));
                actions.Add(UiCard.Button("save", "保存首页设置"));
                break;
            case Section.Baidu:
                body.Add(Heading("百度通用文本翻译"));
                body.Add(Toggle("enabled", "启用百度", e.BaiduEnabled));
                body.Add(Input("account", "百度翻译开放平台 APP ID", e.BaiduAppId));
                body.Add(Toggle("advanced", "已开通百度高级版或更高版本", e.BaiduAdvanced));
                body.Add(UiCard.Label("接收原文的域名为 fanyi-api.baidu.com。更换 APP ID 后先保存，再为新账号输入密钥。"));
                AddSecret(body, actions, keyId, EngineId.Baidu, e.BaiduAppId);
                actions.Add(UiCard.Button("test-this", "测试此引擎"));
                break;
            case Section.Ai:
                body.Add(Heading("AI 翻译"));
                body.Add(Toggle("enabled", "启用 AI", e.AiEnabled));
                body.Add(Input("endpoint", "兼容 Chat Completions 的 HTTPS 服务地址", e.AiBaseUrl));
                body.Add(Input("model", "模型名", e.AiModel));
                var preset = new TranslationSettings();
                body.Add(UiCard.Label($"DeepSeek 预设：{preset.AiBaseUrl} · {preset.AiModel}。更换域名或端口时先保存地址，再为新服务填写密钥。"));
                AddSecret(body, actions, keyId, EngineId.Ai, TranslationService.GetAiOrigin(e.AiBaseUrl));
                body.Add(Input("prompt", "AI 翻译提示词", e.AiPrompt, multiline: true));
                body.Add(UiCard.Label("扩展会另外传入原文和目标语言。此处的提示词只对 AI 生效。"));
                actions.Add(UiCard.Button("reset", "恢复默认提示词并保存本组"));
                actions.Add(UiCard.Button("test-this", "测试此引擎"));
                break;
            case Section.Test:
                body.Add(Heading("引擎测速"));
                body.Add(UiCard.Label($"仅在点击测试时向所选服务发送固定样句「{TranslationService.TestSentence}」，可能消耗少量额度。测试不读取剪贴板、不使用缓存，也不会切换到另一家。"));
                body.Add(UiCard.Plain($"百度　https://fanyi-api.baidu.com\nAI　{TranslationService.GetAiOrigin(e.AiBaseUrl) ?? "未配置有效地址"} · {e.AiModel}"));
                body.Add(UiCard.Label(_testing ? "正在测试…" : "测速结果", true));
                body.Add(UiCard.Plain(string.IsNullOrWhiteSpace(_report) ? "尚无测试记录。" : _report));
                if (!_testing)
                {
                    actions.Add(UiCard.Button("test-baidu", "测试百度"));
                    actions.Add(UiCard.Button("test-ai", "测试 AI"));
                    actions.Add(UiCard.Button("test-all", "测试全部已启用引擎"));
                }
                break;
        }
        return new UiCard([.. body], [.. actions],
            (action, fields) => Submit(section, generation, config, keyId, action, fields), version: "1.5");
    }

    private void AddSecret(List<object> body, List<object> actions, string id, EngineId engine, string? binding)
    {
        bool valid = !string.IsNullOrWhiteSpace(binding);
        bool saved = valid && _store.ReadSecret(engine, binding!) != null;
        string title = engine == EngineId.Ai ? "API Key" : "百度专用密钥";
        body.Add(UiCard.Plain(valid ? $"当前绑定：{binding}　{(saved ? "已保存密钥" : "尚无密钥")}" : "先保存账号或服务地址，再填写对应密钥。"));
        if (valid)
        {
            // No value property, ever. A new element ID after saving also drops
            // the old password box when the host reuses the Adaptive Card tree.
            body.Add(new { type = "Input.Text", id, label = title, style = "password", placeholder = saved ? "留空沿用已保存的密钥" : "输入此账号或服务的密钥" });
        }
        actions.Add(UiCard.Button("save", engine == EngineId.Ai ? "保存 AI 设置" : "保存百度设置"));
        if (saved) actions.Add(UiCard.Button("remove", "移除此密钥并保存本组"));
    }

    private static object Heading(string text) => new { type = "TextBlock", text, wrap = true, weight = "Bolder", size = "Medium" };
    private static object Input(string id, string label, string? value, bool multiline = false) =>
        new { type = "Input.Text", id, label, value = value ?? "", isMultiline = multiline };
    private static object Toggle(string id, string title, bool enabled) =>
        new { type = "Input.Toggle", id, title, valueOn = "on", valueOff = "off", value = enabled ? "on" : "off" };
    private static object Choice(string id, string label, string value, params (string Value, string Title)[] values) =>
        new { type = "Input.ChoiceSet", id, label, value, style = "compact", choices = values.Select(x => new { title = x.Title, value = x.Value }).ToArray() };

    // Status updates use a separate form, so validation never reconstructs an
    // unfinished editor. Only safe local messages enter this data binding.
    private sealed partial class SettingsNotice : FormContent
    {
        private int _sequence;
        private readonly object _updateLock = new();
        internal SettingsNotice()
        {
            TemplateJson = """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"TextBlock","text":"${message}","wrap":true,"isSubtle":true}]}""";
            DataJson = """{"message":""}""";
        }
        internal void Set(string message)
        {
            int sequence = Interlocked.Increment(ref _sequence);
            _ = Task.Run(() =>
            {
                lock (_updateLock)
                {
                    if (sequence != Volatile.Read(ref _sequence)) return;
                    try { DataJson = JsonSerializer.Serialize(new { message }); }
                    catch (System.Runtime.InteropServices.COMException) { }
                }
            });
        }
    }
}
