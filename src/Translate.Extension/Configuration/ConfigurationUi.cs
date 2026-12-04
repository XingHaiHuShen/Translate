using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Translate.Core;

namespace Translate.Extension;

/// <summary>All configuration is hosted in CmdPal's native Settings → Extensions section.</summary>
public sealed partial class EmbeddedSettingsPage : ContentPage
{
    private enum Section { Home, Baidu, Ai, Edge, Test }
    private readonly object _gate = new();
    private readonly TranslationService _service;
    private readonly SettingsStore _store;
    private readonly Func<CancellationToken, Task<string>> _checkLocal, _prepareLocal;
    private readonly UiCard _navigation;
    private readonly string _navigationData;
    private readonly object _noticeLock = new();
    private int _noticeVersion;
    private UiCard? _editor;
    private Section _section;
    private int _generation, _refreshQueued;
    private bool _testing = false, _checking = false, _confirmDelete;
    private string _report = "", _edgeStatus = "尚未检查语言包。";
    private string? _aiId;
    private (string Mode, bool Shortcut, bool Dictionary)? _homeDraft;

    public EmbeddedSettingsPage(TranslationService service) : this(service, ConfigurationStore.Current,
        ct => EdgeLocal.EdgeTranslator.Shared.CheckAsync(ct), ct => EdgeLocal.EdgeTranslator.Shared.PrepareAsync(ct))
    { }

    internal EmbeddedSettingsPage(TranslationService service, SettingsStore store,
        Func<CancellationToken, Task<string>>? checkLocal = null, Func<CancellationToken, Task<string>>? prepareLocal = null)
    {
        _service = service; _store = store;
        _checkLocal = checkLocal ?? (_ => Task.FromResult("本机无法检查语言包。"));
        _prepareLocal = prepareLocal ?? (_ => Task.FromResult("本机无法准备语言包。"));
        Id = "translate.settings"; Name = "翻译设置"; Title = Name;
        Icon = new IconInfo("\uE713");
        _navigation = new UiCard([UiCard.Label("切换前请先保存修改。")],
            [Btn("home", "首页与排序"), Btn("baidu", "百度"), Btn("ai", "AI 配置"), Btn("edge", "Edge 本地"), Btn("test", "测速")],
            (action, _) =>
            {
                Section? target = action switch { "home" => Section.Home, "baidu" => Section.Baidu, "ai" => Section.Ai, "edge" => Section.Edge, "test" => Section.Test, _ => null };
                lock (_gate)
                {
                    if (target != null && target != _section)
                    {
                        _section = target.Value; _confirmDelete = false; _homeDraft = null; SetNotice(""); Invalidate();
                    }
                }
                return CommandResult.KeepOpen();
            }, version: "1.5");
        // The template engine removes this element altogether when there is no
        // message. Updating only navigation data never reconstructs a dirty editor.
        var template = JsonNode.Parse(_navigation.TemplateJson)!.AsObject();
        template["body"]!.AsArray().Add(new JsonObject { ["$when"] = "${hasNotice}", ["type"] = "TextBlock", ["text"] = "${notice}", ["wrap"] = true });
        _navigationData = _navigation.DataJson;
        _navigation.DataJson = NoticeData("");
        _navigation.TemplateJson = template.ToJsonString();
    }

    private string NoticeData(string text)
    {
        var data = JsonNode.Parse(_navigationData)!.AsObject();
        data["hasNotice"] = text.Length > 0; data["notice"] = text;
        return data.ToJsonString();
    }

    private void SetNotice(string text)
    {
        int seq = Interlocked.Increment(ref _noticeVersion);
        _ = Task.Run(() =>
        {
            lock (_noticeLock)
            {
                if (seq != Volatile.Read(ref _noticeVersion)) return;
                try { _navigation.DataJson = NoticeData(text); } catch (System.Runtime.InteropServices.COMException) { }
            }
        });
    }

    public override IContent[] GetContent()
    {
        lock (_gate)
        {
            _editor ??= BuildEditor(_section, _generation, _store.Load());
            return [_navigation, _editor];
        }
    }

    private void Invalidate()
    {
        _editor = null; _generation++;
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            try { RaiseItemsChanged(); } catch (System.Runtime.InteropServices.COMException) { }
        });
    }

    private static object Btn(string id, string label) => UiCard.Button(id, label);
    private static object Row(params object[] actions) => new { type = "ActionSet", actions };
    private static object Heading(string text) => new { type = "TextBlock", text, wrap = true, weight = "Bolder", size = "Medium" };
    private static object Input(string id, string label, string? value, bool multiline = false) => new { type = "Input.Text", id, label, value = value ?? "", isMultiline = multiline };
    private static object Toggle(string id, string title, bool on) => new { type = "Input.Toggle", id, title, valueOn = "on", valueOff = "off", value = on ? "on" : "off" };
    private static object Choice(string id, string label, string value, params (string Value, string Title)[] items) =>
        new { type = "Input.ChoiceSet", id, label, value, style = "compact", choices = items.Select(x => new { title = x.Title, value = x.Value }).ToArray() };
    private static string Destination(EngineProfile p) => p.Kind switch { EngineId.Ai => TranslationService.GetAiOrigin(p.AiBaseUrl) ?? "未设置地址", EngineId.Baidu => "https://fanyi-api.baidu.com", _ => "本机" };

    private UiCard BuildEditor(Section section, int generation, ExtensionConfig config)
    {
        var list = config.Engines.GetProfiles(); List<object> body = []; List<object> actions = [];
        var keyId = "newKey" + generation;
        EngineProfile? profile = null;
        if (_store.LoadWarning is { } warning) body.Add(UiCard.Plain(warning));
        switch (section)
        {
            case Section.Home:
                body.Add(Heading("首页翻译"));
                body.Add(Choice("mode", "翻译时机", _homeDraft?.Mode ?? (config.AutoPreview ? "auto" : "manual"), ("manual", "手动翻译"), ("auto", "自动预览")));
                body.Add(UiCard.Label("自动预览可能将普通搜索词发给云端引擎。"));
                body.Add(Toggle("shortcut", "输入「tr 原文」直接翻译", _homeDraft?.Shortcut ?? config.ShortcutEnabled));
                body.Add(Toggle("dictionary", "单词优先查本地词典", _homeDraft?.Dictionary ?? config.DictionaryEnabled));
                body.Add(Heading("引擎优先级"));
                body.Add(UiCard.Label("引擎失败时，按顺序将原文交给下一个已启用的引擎。排序立即生效。"));
                for (int i = 0; i < list.Length; i++)
                {
                    var item = list[i]; var buttons = new List<object>();
                    if (i > 0) buttons.Add(Btn("up/" + item.Id, "上移")); if (i + 1 < list.Length) buttons.Add(Btn("down/" + item.Id, "下移"));
                    var columns = new List<object> { new { type = "Column", width = "stretch", verticalContentAlignment = "Center", items = new[] { UiCard.Plain($"{i + 1}. {item.Name}　{(item.Enabled ? "已启用" : "已停用")}") } } };
                    if (buttons.Count > 0) columns.Add(new { type = "Column", width = "auto", items = new[] { Row([.. buttons]) } });
                    body.Add(new { type = "ColumnSet", separator = i > 0, columns });
                }
                if (list.Length > 1)
                {
                    body.Add(Choice("moveId", "要移动的引擎", list[0].Id, list.Select(p => (p.Id, p.Name)).ToArray()));
                    body.Add(Choice("movePosition", "目标位置", "1", Enumerable.Range(1, list.Length).Select(i => (i.ToString(), $"第 {i} 位")).ToArray()));
                    body.Add(Row(Btn("move", "移动")));
                }
                actions.Add(Btn("save", "保存")); break;
            case Section.Baidu:
                profile = list.FirstOrDefault(p => p.Kind == EngineId.Baidu);
                if (profile != null)
                {
                    body.Add(Heading("百度翻译")); body.Add(Toggle("enabled", "启用", profile.Enabled));
                    body.Add(Input("account", "APP ID", profile.BaiduAppId)); body.Add(Toggle("advanced", "已开通高级版或以上版本", profile.BaiduAdvanced));
                    body.Add(UiCard.Label("原文发送至 fanyi-api.baidu.com。"));
                    AddSecret(body, actions, keyId, profile); actions.Add(Btn("test-this", "测速（可能计费）"));
                }
                break;
            case Section.Ai:
                var ais = list.Where(p => p.Kind == EngineId.Ai).ToArray();
                profile = ais.FirstOrDefault(p => p.Id == _aiId) ?? ais.FirstOrDefault(); _aiId = profile?.Id;
                body.Add(Heading("AI 配置"));
                if (ais.Length > 1)
                {
                    body.Add(Choice("selectedAi", "选择配置", profile!.Id, ais.Select(p => (p.Id, p.Name)).ToArray()));
                    body.Add(Row(Btn("select-ai", "编辑"), Btn("add-ai", "添加配置")));
                }
                else body.Add(Row(Btn("add-ai", "添加配置")));
                if (profile == null) { body.Add(UiCard.Label("暂无配置。")); break; }
                body.Add(Input("name", "配置名称", profile.Name)); body.Add(Toggle("enabled", "启用此配置", profile.Enabled));
                body.Add(Input("endpoint", "服务地址（HTTPS，兼容 Chat Completions）", profile.AiBaseUrl));
                body.Add(Input("model", "模型名", profile.AiModel));
                AddSecret(body, actions, keyId, profile);
                body.Add(Input("prompt", "翻译提示词", profile.AiPrompt, true));
                body.Add(Row(Btn("reset", "恢复默认提示词并保存"), Btn("test-this", "测速（可能计费）")));
                if (_confirmDelete) body.Add(UiCard.Plain($"将删除「{profile.Name}」及其密钥。"));
                body.Add(_confirmDelete ? Row(Btn("delete-confirm", "确认删除"), Btn("delete-cancel", "取消")) : Row(Btn("delete", "删除配置")));
                break;
            case Section.Edge:
                profile = list.FirstOrDefault(p => p.Kind == EngineId.EdgeLocal);
                body.Add(Heading("Edge 本地翻译"));
                if (profile != null && !_checking) body.Add(Toggle("enabled", "启用", profile.Enabled));
                body.Add(UiCard.Label("在 Edge 中选择翻译方向并联网下载语言包。翻译和测速只使用本机模型。"));
                body.Add(UiCard.Plain(_edgeStatus));
                if (!_checking) { actions.Add(Btn("save", "保存")); actions.Add(Btn("edge-check", "检查状态")); actions.Add(Btn("edge-prepare", "准备语言包")); actions.Add(Btn("test-this", "测速")); }
                break;
            case Section.Test:
                body.Add(Heading("引擎测速"));
                body.Add(UiCard.Label($"样句：{TranslationService.TestSentence}"));
                body.Add(UiCard.Label("仅测试已启用的引擎。云端测速可能计费。"));
                foreach (var p in list) body.Add(UiCard.Plain($"{p.Name}　{Destination(p)}{(p.Kind == EngineId.Ai ? " · " + p.AiModel : "")}"));
                if (!_testing && list.Length > 0)
                {
                    body.Add(Choice("testId", "选择引擎", list[0].Id, list.Select(p => (p.Id, p.Name)).ToArray()));
                    actions.Add(Btn("test-one", "测试所选")); actions.Add(Btn("test-all", "测试全部"));
                }
                body.Add(UiCard.Label("测速结果", true)); body.Add(UiCard.Plain(_report.Length == 0 ? "尚未测速。" : _report)); break;
        }
        return new UiCard([.. body], [.. actions], (action, fields) => Submit(section, generation, config, profile, keyId, action, fields), version: "1.5");
    }

    private void AddSecret(List<object> body, List<object> actions, string keyId, EngineProfile profile)
    {
        var binding = TranslationService.CredentialBinding(profile);
        bool saved = binding != null && _store.ReadSecret(profile.Kind, binding) != null;
        var isAi = profile.Kind == EngineId.Ai;
        if (binding == null) body.Add(UiCard.Label(isAi ? "先保存服务地址，再填写密钥。" : "先保存 APP ID，再填写密钥。"));
        else
        {
            var target = isAi ? Destination(profile) : profile.BaiduAppId;
            var changed = isAi ? "更换域名或端口后" : "更换 APP ID 后";
            body.Add(UiCard.Plain($"密钥绑定至 {target}。{changed}，先保存再填写新密钥。"));
        }
        if (binding != null) body.Add(new { type = "Input.Text", id = keyId, label = profile.Kind == EngineId.Ai ? "API Key" : "百度专用密钥", style = "password", placeholder = saved ? "已保存，留空沿用" : "输入密钥" });
        actions.Add(Btn("save", "保存"));
        if (saved) actions.Add(Btn("remove", "移除密钥并保存"));
    }
}
