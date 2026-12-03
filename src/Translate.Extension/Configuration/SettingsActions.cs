using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Translate.Core;

namespace Translate.Extension;

public sealed partial class EmbeddedSettingsPage
{
    private static ExtensionConfig WithProfiles(ExtensionConfig cfg, IEnumerable<EngineProfile> profiles) =>
        cfg with { Engines = new TranslationSettings { Profiles = profiles.ToArray() } };

    private ICommandResult Submit(Section section, int generation, ExtensionConfig shown, EngineProfile? p, string keyId, string action, JsonObject fields)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(action) || section != _section || generation != _generation) return CommandResult.KeepOpen();
            try
            {
                if (shown.Revision != _store.Load().Revision) throw new ConfigurationConflict("设置已在另一页面更新，请查看新的配置后再操作。");
                var list = shown.Engines.GetProfiles().ToList();
                string Get(string id) => UiCard.Field(fields, id) ?? throw new ArgumentException("未收到完整表单，请重新打开当前分组。");
                bool Flag(string id) => Get(id) switch { "on" => true, "off" => false, _ => throw new ArgumentException("开关值无效。") };
                void Saved(string text) { SetNotice(text); Invalidate(); }
                if (section == Section.Test)
                {
                    if (action == "test-all") StartTests(shown, null);
                    else if (action == "test-one" && list.Any(x => x.Id == Get("testId"))) StartTests(shown, Get("testId"));
                    return CommandResult.KeepOpen();
                }
                if (section == Section.Home)
                {
                    var mode = Get("mode"); if (mode is not ("manual" or "auto")) throw new ArgumentException("首页模式无效。");
                    bool shortcut = Flag("shortcut");
                    if (action == "save") { _store.Save(shown with { AutoPreview = mode == "auto", ShortcutEnabled = shortcut }, shown.Revision); _homeDraft = null; Saved("已保存首页设置。"); }
                    else if (action == "move" || action.StartsWith("up/", StringComparison.Ordinal) || action.StartsWith("down/", StringComparison.Ordinal))
                    {
                        string id = action == "move" ? Get("moveId") : action[(action.IndexOf('/') + 1)..];
                        int from = list.FindIndex(x => x.Id == id);
                        int to = action == "move" ? (int.TryParse(Get("movePosition"), out var pos) ? pos - 1 : -1) : from + (action.StartsWith("up/", StringComparison.Ordinal) ? -1 : 1);
                        if (from < 0 || to < 0 || to >= list.Count) throw new ArgumentException("请选择有效引擎和目标位置。");
                        if (from != to)
                        {
                            _homeDraft = (mode, shortcut ? "on" : "off");
                            var item = list[from]; list.RemoveAt(from); list.Insert(to, item);
                            _store.Save(WithProfiles(shown, list), shown.Revision);
                            Saved($"「{item.Name}」已移到第 {to + 1} 位。");
                        }
                    }
                    return CommandResult.KeepOpen();
                }
                if (action == "add-ai" && section == Section.Ai && p == null) { AddAi(shown, list); return CommandResult.KeepOpen(); }
                if (p == null) return CommandResult.KeepOpen();
                EngineProfile next = p;
                string? secret = null;
                if (section == Section.Edge)
                {
                    next = p with { Enabled = Flag("enabled") };
                    if (action is "edge-check" or "edge-prepare")
                    {
                        if (next != p) throw new ArgumentException("请先保存 Edge 启用状态，再检查或准备语言包。");
                        EdgeOperation(action == "edge-prepare"); return CommandResult.KeepOpen();
                    }
                }
                else
                {
                    if (p.Kind == EngineId.Baidu) next = p with { BaiduAppId = Get("account").Trim(), BaiduAdvanced = Flag("advanced"), Enabled = Flag("enabled") };
                    else
                    {
                        var name = Get("name").Trim(); var endpoint = Get("endpoint").Trim(); var prompt = action == "reset" ? TranslationSettings.DefaultPrompt : Get("prompt").Trim();
                        if (name.Length is 0 or > 100 || name.Any(char.IsControl)) throw new ArgumentException("请输入 1–100 个字符的配置名称。");
                        if (list.Any(x => x.Id != p.Id && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("此名称已使用，请给配置起一个不同的名字。");
                        if (endpoint.Length > 0 && TranslationService.GetAiOrigin(endpoint) == null) throw new ArgumentException("请填写有效 HTTPS 地址，移除网址内的凭据、查询参数和片段。");
                        if (prompt.Length == 0) throw new ArgumentException("请输入翻译提示词，或恢复默认提示词。");
                        next = p with { Name = name, Enabled = Flag("enabled"), AiBaseUrl = endpoint, AiModel = Get("model").Trim(), AiPrompt = prompt };
                    }
                    var typed = (UiCard.Field(fields, keyId) ?? "").Trim();
                    if (TranslationService.CredentialBinding(p) != TranslationService.CredentialBinding(next) && (typed.Length > 0 || action == "remove"))
                        throw new ArgumentException("账号或服务地址已更改。请清空新输入的密钥，先保存地址，再为新地址填写密钥。");
                    if (action == "remove" && typed.Length > 0) throw new ArgumentException("请先清空刚输入的新密钥，再移除已保存的密钥。");
                    if (typed.Length > 1280 || typed.Any(char.IsControl)) throw new ArgumentException("密钥过长或含有控制字符。");
                    secret = action == "remove" ? "" : typed.Length > 0 ? typed : null;
                }
                bool dirty = next != p || secret != null;
                if (section == Section.Ai && action is "select-ai" or "add-ai" or "delete" or "delete-confirm" or "delete-cancel")
                {
                    if (dirty) throw new ArgumentException("当前配置有未保存修改。请先保存，再切换、添加或删除配置。");
                    if (action == "select-ai")
                    {
                        var selected = Get("selectedAi");
                        if (list.Any(x => x.Kind == EngineId.Ai && x.Id == selected)) { _aiId = selected; _confirmDelete = false; Saved(""); }
                    }
                    else if (action == "add-ai") AddAi(shown, list);
                    else if (action == "delete-confirm" && _confirmDelete)
                    {
                        list.RemoveAll(x => x.Id == p.Id); _store.Save(WithProfiles(shown, list), shown.Revision);
                        _confirmDelete = false; _aiId = null; Saved($"已删除「{p.Name}」及其密钥。");
                    }
                    else if (action == "delete" || action == "delete-cancel") { _confirmDelete = action == "delete"; Saved(""); }
                    return CommandResult.KeepOpen();
                }
                if (action == "test-this")
                {
                    if (dirty) throw new ArgumentException("请先保存当前配置，再为此引擎测速。");
                    _section = Section.Test; _confirmDelete = false; if (_testing) Invalidate(); else StartTests(shown, p.Id);
                    return CommandResult.KeepOpen();
                }
                if (action is not ("save" or "remove" or "reset")) return CommandResult.KeepOpen();
                list[list.FindIndex(x => x.Id == p.Id)] = next;
                _store.Save(WithProfiles(shown, list), shown.Revision, p.Id, secret); _confirmDelete = false;
                Saved(action switch { "remove" => "已移除此实例的密钥。", "reset" => "已恢复默认提示词并保存配置。", _ => "已保存配置。" });
            }
            catch (ConfigurationConflict e) { SetNotice(e.Message); Invalidate(); }
            catch (ArgumentException e) { SetNotice(e.Message); }
            catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException) { SetNotice("保存失败，请检查设置目录与 Windows 凭据管理器。"); }
        }
        return CommandResult.KeepOpen();
    }

    private void AddAi(ExtensionConfig shown, List<EngineProfile> list)
    {
        int n = 1; while (list.Any(p => p.Name == $"AI 配置 {n}")) n++;
        var profile = EngineProfile.NewAi() with { Name = $"AI 配置 {n}", Enabled = false };
        int pos = list.Count > 0 && list[^1].Kind == EngineId.EdgeLocal ? list.Count - 1 : list.Count;
        list.Insert(pos, profile); _store.Save(WithProfiles(shown, list), shown.Revision); _aiId = profile.Id; _confirmDelete = false;
        SetNotice($"已添加「{profile.Name}」。填写服务配置后可启用。"); Invalidate();
    }

    private void EdgeOperation(bool prepare)
    {
#if TRANSLATE_SIMULATED
        _edgeStatus="开发模拟版不会访问或下载真实模型，请在正常版检查。"; Invalidate();
#else
        if (_checking) return; _checking = true; _edgeStatus = prepare ? "正在准备本地中英模型…" : "正在检查本地运行时与中英模型…"; Invalidate();
        _ = Task.Run(async () =>
        {
            string result;
            try { result = await (prepare ? _prepareLocal : _checkLocal)(CancellationToken.None).ConfigureAwait(false); }
            catch { result = "无法完成本地模型操作，请检查 Edge 运行时后重试。"; }
            lock (_gate) { _checking = false; _edgeStatus = result; if (_section == Section.Edge) Invalidate(); }
        });
#endif
    }

    private void StartTests(ExtensionConfig snapshot, string? onlyId)
    {
#if TRANSLATE_SIMULATED
        _report="开发模拟版不会调用真实翻译服务。请切换到正常版后测速。";SetNotice("");Invalidate();
#else
        if (_testing) return;
        _testing = true; _report = "正在测试，请稍候。"; SetNotice(""); Invalidate();
        var profiles = snapshot.Engines.GetProfiles().Where(p => onlyId == null ? p.Enabled : p.Id == onlyId).ToArray();
        _ = Task.Run(async () =>
        {
            var lines = new List<string>(); if (profiles.Length == 0) lines.Add("没有已启用的引擎。");
            try
            {
                foreach (var p in profiles)
                {
                    lines.Add($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}　{p.Name}　{Destination(p)}{(p.Kind == EngineId.Ai ? " · " + p.AiModel : "")}");
                    if (snapshot.Revision != _store.Load().Revision) { lines.Add("跳过：配置已更改，请确认新地址后重试。"); break; }
                    var issue = _service.ConfigurationIssue(p.Id, snapshot.Engines);
                    if (issue != null) { lines.Add("跳过：" + issue); lines.Add(""); continue; }
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        var result = await _service.TestSnapshotAsync(p.Id, snapshot.Engines, CancellationToken.None).ConfigureAwait(false);
                        lines.Add($"可用　完整响应 {result.Elapsed.TotalMilliseconds:N0} 毫秒　{result.Source}");
                        lines.Add("样句译文：" + (result.Text.Length > 1000 ? result.Text[..1000] + "…" : result.Text));
                    }
                    catch (TranslationException e) { lines.Add($"失败　已用时 {timer.Elapsed.TotalMilliseconds:N0} 毫秒　{e.Message}"); }
                    lines.Add("");
                }
            }
            catch { lines.Add("无法完成测试，请检查本机配置后重试。"); }
            finally { lock (_gate) { _testing = false; _report = string.Join("\n", lines).TrimEnd(); if (_section == Section.Test) Invalidate(); } }
        });
#endif
    }
}
