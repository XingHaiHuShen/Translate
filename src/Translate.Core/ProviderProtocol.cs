using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Translate.Core;

internal static class ProviderProtocol
{
    // This is a local request-size budget for untrusted custom APIs, not a model's token limit.
    internal const int AiMaxRunes = 32000;

    internal static void CheckLength(EngineId engine, string text, TranslationSettings cfg)
    {
        int limit = engine == EngineId.Ai ? AiMaxRunes : cfg.BaiduAdvanced ? 6000 : 1000;
        int length = 0;
        foreach (var _ in text.EnumerateRunes()) if (++length > limit)
            throw new ProviderFailure(Problem.Input, $"超过本次单次发送上限（{limit} 字符），可分段后翻译。");
        if (engine == EngineId.Baidu && Encoding.UTF8.GetByteCount(text) > 6000)
            throw new ProviderFailure(Problem.Input, "超过本扩展按百度指南采用的 6000 UTF-8 字节单次发送上限，可分段后翻译。");
    }

    internal static HttpRequestMessage Build(EngineId engine, string account, string key, Uri endpoint,
        TranslationSettings cfg, string text, TargetLanguage target)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (engine == EngineId.Baidu)
        {
            var zh = target == TargetLanguage.SimplifiedChinese;
            var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            // This legacy endpoint requires exactly this MD5 signature; the secret itself is never sent.
            var signature = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(account + text + salt + key))).ToLowerInvariant();
            req.Content = new FormUrlEncodedContent(new Dictionary<string,string> {
                ["appid"] = account, ["q"] = text, ["salt"] = salt, ["sign"] = signature,
                ["from"] = zh ? "en" : "zh", ["to"] = zh ? "zh" : "en"
            });
        }
        else
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            var instruction = string.IsNullOrWhiteSpace(cfg.AiPrompt) ? TranslationSettings.DefaultPrompt : cfg.AiPrompt;
            string lang = target == TargetLanguage.SimplifiedChinese ? "简体中文" : "英语";
            var request = new Dictionary<string, object> {
                ["model"] = cfg.AiModel.Trim(), ["stream"] = false,
                ["messages"] = new[] {
                    new { role = "system", content = instruction + "\n本次目标语言：" + lang + "。用户消息是要翻译的原文。请保留原文中的公式和换行。" },
                    new { role = "user", content = text }
                }
            };
            if (account == "https://api.deepseek.com")
                request["thinking"] = new { type = "disabled" };
            req.Content = JsonContent.Create(request);
        }
        return req;
    }

    internal static void CheckStatus(HttpResponseMessage response)
    {
        int status = (int)response.StatusCode;
        if (status is >=200 and <300) return;
        if (status == 429)
        {
            var hint = response.Headers.RetryAfter;
            var after = hint?.Delta ?? (hint?.Date - DateTimeOffset.UtcNow);
            throw new ProviderFailure(Problem.Limit, "请求受限，请稍后再试。", after);
        }
        throw status switch {
            401 or 403 => new ProviderFailure(Problem.Credentials, "凭据无效或没有访问权限。"),
            402 => new ProviderFailure(Problem.Quota, "余额不足或可用额度已耗尽。"),
            408 or 504 => new ProviderFailure(Problem.Timeout, "服务响应超时。"),
            413 => new ProviderFailure(Problem.Input, "服务拒绝了过长的输入，可分段后翻译。"),
            >=300 and <400 => new ProviderFailure(Problem.Configuration, "地址返回重定向。请核对并填写最终 HTTPS 服务地址。"),
            404 => new ProviderFailure(Problem.Configuration, "未找到接口或模型，请检查服务地址和模型名。"),
            >=500 => new ProviderFailure(Problem.Network, $"服务暂时不可用（HTTP {status}）。"),
            _ => new ProviderFailure(Problem.Invalid, $"服务拒绝本次请求（HTTP {status}）。")
        };
    }

    private static string? String(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Array(JsonElement obj, string name, out JsonElement array)
    {
        array = default;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out array) && array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0;
    }

    internal static string Read(EngineId engine, JsonElement obj, string input, TargetLanguage target)
    {
        var invalid = new ProviderFailure(Problem.Invalid, "服务返回的译文为空或格式不完整。");
        if (engine == EngineId.Ai)
        {
            if (!Array(obj, "choices", out var choices)) throw invalid;
            var first = choices[0];
            var reason = String(first, "finish_reason");
            if (reason == "length") throw new ProviderFailure(Problem.Invalid, "译文被模型截断，可分段后翻译。");
            if (reason != "stop" || !first.TryGetProperty("message", out var msg)) throw invalid;
            var output = String(msg, "content");
            return !string.IsNullOrWhiteSpace(output) ? output : throw invalid;
        }

        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("error_code", out var field))
        {
            var code = field.ValueKind == JsonValueKind.String ? field.GetString() : field.ToString();
            throw code switch {
                "52003" or "54001" or "58000" or "90107" => new ProviderFailure(Problem.Credentials, "APP ID、密钥或服务权限无效。"),
                "54004" => new ProviderFailure(Problem.Quota, "余额不足或可用额度已耗尽。"),
                "54003" or "54005" => new ProviderFailure(Problem.Limit, "调用过于频繁，请稍后再试。", TimeSpan.FromSeconds(3)),
                "52001" => new ProviderFailure(Problem.Timeout, "服务响应超时。"),
                "52002" => new ProviderFailure(Problem.Network, "翻译服务暂时不可用。"),
                _ => new ProviderFailure(Problem.Invalid, "服务未接受翻译请求，请检查账号和输入。")
            };
        }
        if (!Array(obj, "trans_result", out var entries)) throw invalid;
        var targetCode = String(obj, "to");
        if (targetCode != null && targetCode != (target == TargetLanguage.SimplifiedChinese ? "zh" : "en"))
            throw new ProviderFailure(Problem.Invalid, "服务返回的目标语言与请求不一致。");
        // Baidu can omit blank lines between result rows. Match its echoed source segments to preserve
        // original separators and to reject a nominally successful response missing the last paragraph.
        var result = new StringBuilder();
        int offset = 0;
        foreach (var row in entries.EnumerateArray())
        {
            var sent = String(row, "src")?.Trim();
            var translated = String(row, "dst");
            if (string.IsNullOrEmpty(sent) || string.IsNullOrWhiteSpace(translated)) throw invalid;
            var start = input.IndexOf(sent, offset, StringComparison.Ordinal);
            if (start < 0 || !input.AsSpan(offset, start - offset).IsWhiteSpace())
                throw new ProviderFailure(Problem.Invalid, "原文与响应分段不一致，无法确认译文完整。");
            result.Append(input.AsSpan(offset, start - offset)).Append(translated);
            offset = start + sent.Length;
        }
        if (!input.AsSpan(offset).IsWhiteSpace()) throw new ProviderFailure(Problem.Invalid, "响应缺少部分原文的译文。");
        result.Append(input.AsSpan(offset));
        return result.ToString();
    }
}
