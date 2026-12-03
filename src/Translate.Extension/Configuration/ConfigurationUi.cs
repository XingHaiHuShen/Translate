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
    private string _report = "", _edgeStatus = "尚未检查此设备的翻译模型。";
    private string? _aiId;
    private (string Mode, string Shortcut)? _homeDraft;

    public EmbeddedSettingsPage(TranslationService service) : this(service, ConfigurationStore.Current,
        ct => EdgeLocal.EdgeTranslator.Shared.CheckAsync(ct), ct => EdgeLocal.EdgeTranslator.Shared.PrepareAsync(ct))
    { }

    internal EmbeddedSettingsPage(TranslationService service, SettingsStore store,
        Func<CancellationToken, Task<string>>? checkLocal = null, Func<CancellationToken, Task<string>>? prepareLocal = null)
    {
        _service = service; _store = store;
        _checkLocal = checkLocal ?? (_ => Task.FromResult("此运行环境未接入本地模型。"));
        _prepareLocal = prepareLocal ?? (_ => Task.FromResult("此运行环境未接入模型准备功能。"));
        Id = "translate.settings"; Name = "翻译设置与测速"; Title = Name;
        Icon = new IconInfo("\uE713");
        _navigation = new UiCard([UiCard.Label("Translate 设置", true), UiCard.Label("切换分组前，请先保存当前修改。")],
            [Btn("home", "首页与顺序"), Btn("baidu", "百度"), Btn("ai", "AI 配置"), Btn("edge", "Edge 本地"), Btn("test", "引擎测速")],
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
    private static string Destination(EngineProfile p) => p.Kind switch { EngineId.Ai => TranslationService.GetAiOrigin(p.AiBaseUrl) ?? "地址未配置", EngineId.Baidu => "https://fanyi-api.baidu.com", _ => "本机设备" };

    private UiCard BuildEditor(Section section, int generation, ExtensionConfig config)
    {
        var list = config.Engines.GetProfiles(); List<object> body = []; List<object> actions = [];
        var keyId = "newKey" + generation;
        EngineProfile? profile = null;
        if (_store.LoadWarning is { } warning) body.Add(UiCard.Plain(warning));
        switch (section)
        {
            case Section.Home:
                body.Add(Heading("首页与引擎顺序"));
                body.Add(Choice("mode", "普通首页搜索词", _homeDraft?.Mode ?? (config.AutoPreview ? "auto" : "manual"), ("manual", "仅在选择后翻译"), ("auto", "停顿后自动预览")));
                body.Add(UiCard.Label("自动预览会把停顿后的普通搜索词发送给翻译服务。"));
                body.Add(Toggle("shortcut", "允许 tr 空格 原文 直接预览", _homeDraft is { } d ? d.Shortcut == "on" : config.ShortcutEnabled));
                body.Add(Heading("引擎优先级"));
                body.Add(UiCard.Label("按从上到下的顺序尝试已启用的引擎。移动后立即生效，首页选项仍由「保存首页设置」保存。"));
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
                    body.Add(Choice("moveId", "直接移动引擎", list[0].Id, list.Select(p => (p.Id, p.Name)).ToArray()));
                    body.Add(Choice("movePosition", "目标位置", "1", Enumerable.Range(1, list.Length).Select(i => (i.ToString(), $"第 {i} 位")).ToArray()));
                    body.Add(Row(Btn("move", "移到所选位置")));
                }
                actions.Add(Btn("save", "保存首页设置")); break;
            case Section.Baidu:
                profile = list.FirstOrDefault(p => p.Kind == EngineId.Baidu);
                if (profile != null)
                {
                    body.Add(Heading("百度通用文本翻译")); body.Add(Toggle("enabled", "启用百度", profile.Enabled));
                    body.Add(Input("account", "百度 APP ID", profile.BaiduAppId)); body.Add(Toggle("advanced", "已开通百度高级版或更高版本", profile.BaiduAdvanced));
                    body.Add(UiCard.Label("原文发送到 fanyi-api.baidu.com。更换 APP ID 时先保存账号，再填写新密钥。"));
                    AddSecret(body, actions, keyId, profile); actions.Add(Btn("test-this", "测试此引擎"));
                }
                break;
            case Section.Ai:
                var ais = list.Where(p => p.Kind == EngineId.Ai).ToArray();
                profile = ais.FirstOrDefault(p => p.Id == _aiId) ?? ais.FirstOrDefault(); _aiId = profile?.Id;
                body.Add(Heading("AI 配置"));
                if (ais.Length > 1)
                {
                    body.Add(Choice("selectedAi", "选择要编辑的配置", profile!.Id, ais.Select(p => (p.Id, p.Name)).ToArray()));
                    body.Add(Row(Btn("select-ai", "打开所选配置"), Btn("add-ai", "添加 AI 配置")));
                }
                else body.Add(Row(Btn("add-ai", "添加 AI 配置")));
                if (profile == null) { body.Add(UiCard.Label("尚无 AI 配置。添加后可填写服务地址、模型和密钥。")); break; }
                body.Add(Input("name", "配置名称", profile.Name)); body.Add(Toggle("enabled", "启用此配置", profile.Enabled));
                body.Add(Input("endpoint", "兼容 Chat Completions 的 HTTPS 服务地址", profile.AiBaseUrl));
                body.Add(Input("model", "模型名", profile.AiModel));
                body.Add(UiCard.Label("更换服务域名或端口时先保存地址，再为此配置输入密钥。"));
                AddSecret(body, actions, keyId, profile);
                body.Add(Input("prompt", "此配置的翻译提示词", profile.AiPrompt, true));
                body.Add(Row(Btn("reset", "恢复默认提示词并保存本组"), Btn("test-this", "测试此配置")));
                body.Add(_confirmDelete ? UiCard.Label($"将移除「{profile.Name}」及其专用密钥。其他实例保持原样。") : UiCard.Label("删除后，此配置会从优先级列表和测速页移除。"));
                body.Add(_confirmDelete ? Row(Btn("delete-confirm", "确认删除此配置"), Btn("delete-cancel", "取消删除")) : Row(Btn("delete", "删除此配置")));
                break;
            case Section.Edge:
                profile = list.FirstOrDefault(p => p.Kind == EngineId.EdgeLocal);
                body.Add(Heading("Edge 本地翻译"));
                if (profile != null && !_checking) body.Add(Toggle("enabled", "启用 Edge 本地翻译", profile.Enabled));
                body.Add(UiCard.Label("翻译在本机完成。点击「准备中英语言包」会打开 Edge 的本机准备页，按需选择两个翻译方向。首次下载需要联网，普通翻译和测速不会自动下载。"));
                body.Add(UiCard.Plain(_edgeStatus));
                if (!_checking) { actions.Add(Btn("save", "保存 Edge 设置")); actions.Add(Btn("edge-check", "检查运行时与语言包")); actions.Add(Btn("edge-prepare", "准备中英语言包")); actions.Add(Btn("test-this", "测试此引擎")); }
                break;
            case Section.Test:
                body.Add(Heading("引擎测速"));
                body.Add(UiCard.Label($"点击后使用固定样句「{TranslationService.TestSentence}」。云端测试可能计费，本地引擎只使用已准备的模型。"));
                foreach (var p in list) body.Add(UiCard.Plain($"{p.Name}　{Destination(p)}{(p.Kind == EngineId.Ai ? " · " + p.AiModel : "")}"));
                if (!_testing && list.Length > 0)
                {
                    body.Add(Choice("testId", "单独测试", list[0].Id, list.Select(p => (p.Id, p.Name)).ToArray()));
                    actions.Add(Btn("test-one", "测试所选引擎")); actions.Add(Btn("test-all", "测试全部已启用引擎"));
                }
                body.Add(UiCard.Label(_testing ? "正在测试…" : "测速结果", true)); body.Add(UiCard.Plain(_report.Length == 0 ? "尚无测试记录。" : _report)); break;
        }
        return new UiCard([.. body], [.. actions], (action, fields) => Submit(section, generation, config, profile, keyId, action, fields), version: "1.5");
    }

    private void AddSecret(List<object> body, List<object> actions, string keyId, EngineProfile profile)
    {
        var binding = TranslationService.CredentialBinding(profile);
        bool saved = binding != null && _store.ReadSecret(profile.Kind, binding) != null;
        body.Add(UiCard.Plain(binding == null ? "先保存账号或服务地址，再填写密钥。" : $"当前绑定：{(profile.Kind == EngineId.Ai ? Destination(profile) : profile.BaiduAppId)}　{(saved ? "已保存密钥" : "尚无密钥")}"));
        if (binding != null) body.Add(new { type = "Input.Text", id = keyId, label = profile.Kind == EngineId.Ai ? "API Key" : "百度专用密钥", style = "password", placeholder = saved ? "留空沿用此配置的密钥" : "输入此配置的密钥" });
        actions.Add(Btn("save", profile.Kind == EngineId.Ai ? "保存 AI 配置" : "保存百度设置"));
        if (saved) actions.Add(Btn("remove", "移除此密钥并保存本组"));
    }
}
