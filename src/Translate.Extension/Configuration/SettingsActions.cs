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
    private ICommandResult Submit(Section section, int generation, ExtensionConfig displayed, string keyId, string action, JsonObject fields)
    {
        lock (_gate)
        {
            // Ignore auto-submits without explicit Action.Submit data, and delayed
            // callbacks from a previously visited or already submitted card.
            if (string.IsNullOrWhiteSpace(action) || section != _section || generation != _generation) return CommandResult.KeepOpen();
            try
            {
                if (displayed.Revision != _store.Load().Revision)
                    throw new ConfigurationConflict("设置已更新。请按当前页面显示的服务地址和配置重新操作。");
                if (section == Section.Test)
                {
                    if (action is "test-ai" or "test-baidu" or "test-all")
                        StartTests(displayed, action);
                    return CommandResult.KeepOpen();
                }
                if (action is not ("save" or "remove" or "reset" or "test-this")) return CommandResult.KeepOpen();
                if (((action == "remove" || action == "test-this") && section == Section.Home) || (action == "reset" && section != Section.Ai))
                    return CommandResult.KeepOpen();

                string Get(string id) => UiCard.Field(fields, id) ?? throw new ArgumentException("未收到完整表单，请重新打开当前分组。");
                bool Enabled(string id) => Get(id) switch { "on" => true, "off" => false, _ => throw new ArgumentException("开关值无效，请重新选择。") };
                string? Secret(string? before, string? after)
                {
                    var typed = (UiCard.Field(fields, keyId) ?? "").Trim();
                    if (before != after && (typed.Length > 0 || action == "remove"))
                        throw new ArgumentException("账号或服务地址已更改。请清空新输入的密钥，先保存地址，再为新地址填写密钥。");
                    if (action == "remove" && typed.Length > 0)
                        throw new ArgumentException("要移除已保存的密钥，请先清空刚输入的新密钥。");
                    if (typed.Length > 1280 || typed.Any(char.IsControl))
                        throw new ArgumentException("密钥过长或含有控制字符，请检查后重试。");
                    return action == "remove" ? "" : typed.Length > 0 ? typed : null;
                }

                var next = displayed;
                var old = displayed.Engines;
                string? baiduChange = null, aiChange = null;
                switch (section)
                {
                    case Section.Home:
                        next = displayed with
                        {
                            AutoPreview = Get("mode") switch { "auto" => true, "manual" => false, _ => throw new ArgumentException("首页模式无效。") },
                            ShortcutEnabled = Enabled("shortcut"),
                            Engines = old with { AiFirst = Get("order") switch { "ai" => true, "baidu" => false, _ => throw new ArgumentException("引擎顺序无效。") } }
                        };
                        break;
                    case Section.Baidu:
                        var appId = Get("account").Trim();
                        baiduChange = Secret(old.BaiduAppId, appId);
                        next = displayed with { Engines = old with { BaiduEnabled = Enabled("enabled"), BaiduAdvanced = Enabled("advanced"), BaiduAppId = appId } };
                        break;
                    case Section.Ai:
                        var endpoint = Get("endpoint").Trim();
                        var origin = TranslationService.GetAiOrigin(endpoint);
                        if (endpoint.Length != 0 && origin is null)
                            throw new ArgumentException("请填写有效的 HTTPS 服务地址，移除网址中的凭据、查询参数和片段。");
                        aiChange = Secret(TranslationService.GetAiOrigin(old.AiBaseUrl), origin);
                        var prompt = action == "reset" ? TranslationSettings.DefaultPrompt : Get("prompt").Trim();
                        if (prompt.Length == 0)
                            throw new ArgumentException("请填写 AI 翻译提示词，或使用「恢复默认提示词并保存本组」。");
                        next = displayed with { Engines = old with { AiEnabled = Enabled("enabled"), AiBaseUrl = endpoint, AiModel = Get("model").Trim(), AiPrompt = prompt } };
                        break;
                }

                if (action == "test-this")
                {
                    if (next != displayed || baiduChange != null || aiChange != null)
                        throw new ArgumentException("本组有未保存的修改。请先保存，再测试此引擎。");
                    _section = Section.Test;
                    if (_testing) Invalidate();
                    else StartTests(displayed, section == Section.Baidu ? "test-baidu" : "test-ai");
                    return CommandResult.KeepOpen();
                }

                _store.Save(next, displayed.Revision, baiduChange, aiChange);
                _notice.Set(action switch { "remove" => "已移除密钥并保存本组设置。", "reset" => "已恢复默认提示词并保存本组设置。", _ => "已保存。下次请求使用新设置。" });
                Invalidate();
            }
            catch (ConfigurationConflict e) { _notice.Set(e.Message); Invalidate(); }
            catch (ArgumentException e) { _notice.Set(e.Message); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                _notice.Set("保存失败。请检查设置目录和 Windows 凭据管理器是否可用。");
            }
        }
        return CommandResult.KeepOpen();
    }

    // Called under _gate. Test credentials are bound to the snapshot and service
    // origin visible on the form. No template refresh, edit or navigation can start it.
    private void StartTests(ExtensionConfig snapshot, string action)
    {
#if TRANSLATE_SIMULATED
        _report = "开发模拟版不会调用真实翻译服务。请切换到正常版后测速。";
        _notice.Set("");
        Invalidate();
#else
        if (_testing) return;
        _testing = true;
        _report = "正在测试，请稍候。";
        _notice.Set("");
        Invalidate();
        EngineId[] engines = action switch
        {
            "test-ai" => [EngineId.Ai],
            "test-baidu" => [EngineId.Baidu],
            _ => snapshot.Engines.AiFirst ? [EngineId.Ai, EngineId.Baidu] : [EngineId.Baidu, EngineId.Ai]
        };
        _ = Task.Run(async () =>
        {
            var lines = new List<string>();
            try
            {
                foreach (var id in engines)
                {
                    var cfg = snapshot.Engines;
                    string heading = id == EngineId.Baidu ? "百度 · fanyi-api.baidu.com" :
                        $"AI · {cfg.AiModel} · {TranslationService.GetAiOrigin(cfg.AiBaseUrl) ?? "地址无效"}";
                    lines.Add($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}　{heading}");
                    if (snapshot.Revision != _store.Load().Revision) { lines.Add("跳过：设置已更改，请确认新的接收地址后重试。"); break; }
                    string? issue = _service.ConfigurationIssue(id);
                    if (issue != null) { lines.Add("跳过：" + issue); lines.Add(""); continue; }
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        var result = await _service.TestSnapshotAsync(id, cfg, CancellationToken.None).ConfigureAwait(false);
                        lines.Add($"可用　完整响应 {result.Elapsed.TotalMilliseconds:N0} 毫秒　{result.Source}");
                        var sample = result.Text;
                        if (sample.Length > 1000) sample = sample[..1000] + "…（测试报告只展示前 1000 个字符）";
                        lines.Add("样句译文：" + sample);
                    }
                    catch (TranslationException e)
                    {
                        lines.Add($"失败　已用时 {timer.Elapsed.TotalMilliseconds:N0} 毫秒　{e.Message}");
                    }
                    lines.Add("");
                }
            }
            catch (Exception) { lines.Add("无法完成测试，请检查本机配置后重试。"); }
            finally
            {
                lock (_gate)
                {
                    _testing = false;
                    _report = string.Join("\n", lines).TrimEnd();
                    // Do not rebuild a configuration form the user has started editing.
                    if (_section == Section.Test) Invalidate();
                }
            }
        });
#endif
    }
}
