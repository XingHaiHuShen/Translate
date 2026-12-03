using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Translate.Core;

public sealed class TranslationService : IDisposable
{
    public const string TestSentence = "The meeting starts at nine.";
    private readonly Func<TranslationSettings> _settings;
    private readonly Func<EngineId, string, string?> _readSecret;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Gate> _gates = new();
    private readonly TimeSpan _baiduTimeout;
    private readonly TimeSpan _aiTimeout;

    public TranslationService(Func<TranslationSettings> settings, Func<EngineId, string, string?> readSecret)
        : this(settings, readSecret, new SocketsHttpHandler {
            AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(25)) { }

    internal TranslationService(Func<TranslationSettings> settings, Func<EngineId, string, string?> readSecret,
        HttpMessageHandler handler, TimeSpan baiduTimeout, TimeSpan aiTimeout)
    {
        _settings = settings;
        _readSecret = readSecret;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _baiduTimeout = baiduTimeout;
        _aiTimeout = aiTimeout;
    }

    private sealed class Gate
    {
        internal readonly SemaphoreSlim Admission = new(1, 1);
        internal long NextStart;
        internal long RetryAfter;
        internal string? RejectedFingerprint;
    }

    private sealed record Binding(EngineId Engine, string Account, string Secret, Uri Endpoint, string Source, string Fingerprint);

    public static string? GetAiOrigin(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.HostNameType == UriHostNameType.Unknown || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        return new UriBuilder(uri.Scheme, uri.IdnHost, uri.IsDefaultPort ? -1 : uri.Port).Uri.GetLeftPart(UriPartial.Authority);
    }

    public string? ConfigurationIssue(EngineId engine)
    {
        try { _ = Bind(engine, _settings()); return null; }
        catch (ProviderFailure e) { return e.Message; }
    }

    public Task<TranslationResult> TranslateAsync(string text, TargetLanguage target, CancellationToken ct = default) =>
        RunAsync(null, text, target, false, ct);
    public Task<TranslationResult> OnlyAsync(EngineId engine, string text, TargetLanguage target, CancellationToken ct = default) =>
        RunAsync(engine, text, target, false, ct);
    public Task<TranslationResult> TestAsync(EngineId engine, CancellationToken ct = default) =>
        RunAsync(engine, TestSentence, TargetLanguage.SimplifiedChinese, true, ct);
    public Task<TranslationResult> TestSnapshotAsync(EngineId engine, TranslationSettings snapshot, CancellationToken ct = default) =>
        RunAsync(engine, TestSentence, TargetLanguage.SimplifiedChinese, true, ct, snapshot);

    private async Task<TranslationResult> RunAsync(EngineId? only, string text, TargetLanguage target, bool test, CancellationToken ct, TranslationSettings? snapshot = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) throw new TranslationException("请输入要翻译的文字。");
        var cfg = snapshot ?? _settings();
        EngineId[] order = only is { } id ? [id] : cfg.AiFirst ? [EngineId.Ai, EngineId.Baidu] : [EngineId.Baidu, EngineId.Ai];
        List<string> failures = [];
        foreach (var engine in order)
        {
            ct.ThrowIfCancellationRequested();
            if (only is null && !Enabled(engine, cfg)) continue;
            try
            {
                var binding = Bind(engine, cfg);
                ProviderProtocol.CheckLength(engine, text, cfg);
                return await InvokeAsync(binding, cfg, text, target, test, ct).ConfigureAwait(false);
            }
            catch (ProviderFailure e) { failures.Add($"{Label(engine)}：{e.Message}"); }
        }
        ct.ThrowIfCancellationRequested();
        throw new TranslationException(failures.Count == 0 ? "请在设置中启用并配置至少一种翻译引擎。" : string.Join("；", failures));
    }

    private static bool Enabled(EngineId id, TranslationSettings cfg) => id switch {
        EngineId.Baidu => cfg.BaiduEnabled, EngineId.Ai => cfg.AiEnabled, _ => false };
    private static string Label(EngineId engine) => engine == EngineId.Baidu ? "百度" : "AI";

    private Binding Bind(EngineId engine, TranslationSettings cfg)
    {
        if (!Enabled(engine, cfg)) throw new ProviderFailure(Problem.Configuration, "引擎未启用。");
        string account, source; Uri endpoint;
        if (engine == EngineId.Baidu)
        {
            account = cfg.BaiduAppId?.Trim() ?? "";
            if (account.Length == 0) throw new ProviderFailure(Problem.Configuration, "尚未填写 APP ID。");
            endpoint = new Uri("https://fanyi-api.baidu.com/api/trans/vip/translate");
            source = "百度翻译";
        }
        else
        {
            account = GetAiOrigin(cfg.AiBaseUrl) ?? throw new ProviderFailure(Problem.Configuration, "请填写有效的 HTTPS 服务地址，移除网址内的凭据、查询参数和片段。");
            var root = new Uri(cfg.AiBaseUrl.Trim()).AbsoluteUri.TrimEnd('/');
            endpoint = new Uri(root.EndsWith("/chat/completions", StringComparison.Ordinal) ? root : root + "/chat/completions");
            if (string.IsNullOrWhiteSpace(cfg.AiModel) || cfg.AiModel.Length > 160 || cfg.AiModel.Any(char.IsControl))
                throw new ProviderFailure(Problem.Configuration, "请填写有效的模型名。");
            source = (account == "https://api.deepseek.com" ? "DeepSeek" : endpoint.Authority) + " · " + cfg.AiModel.Trim();
        }
        string? key;
        try { key = _readSecret(engine, account)?.Trim(); }
        catch (Exception e) when (e is not OutOfMemoryException) {
            throw new ProviderFailure(Problem.Configuration, "无法读取本机凭据，请检查引擎设置。");
        }
        if (string.IsNullOrWhiteSpace(key)) throw new ProviderFailure(Problem.Configuration,
            engine == EngineId.Baidu ? "尚未保存该 APP ID 的专用密钥。" : "尚未为此服务地址保存 API Key。");
        if (key.Any(char.IsControl) || (engine == EngineId.Ai && key.Any(c => c > 126 || c <= 32)))
            throw new ProviderFailure(Problem.Configuration, "密钥格式无效，请重新填写。");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return new Binding(engine, account, key, endpoint, source, hash);
    }

    private async Task<TranslationResult> InvokeAsync(Binding b, TranslationSettings cfg, string text, TargetLanguage target, bool test, CancellationToken ct)
    {
        // The standard Baidu rate cap is per APP ID. Replacing a secret does not reset it.
        string scope = b.Engine == EngineId.Baidu ? "bd/" + b.Account : "ai/" + b.Account + "/" + b.Fingerprint;
        var gate = _gates.GetOrAdd(scope, _ => new Gate());
        await gate.Admission.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Stopwatch.GetTimestamp() < Volatile.Read(ref gate.RetryAfter))
                throw new ProviderFailure(Problem.Limit, "服务暂时限流，请稍后再试。");
            if (!test && Volatile.Read(ref gate.RejectedFingerprint) == b.Fingerprint)
                throw new ProviderFailure(Problem.Credentials, "凭据验证失败，请更新密钥或在设置中重新测试。");
            if (b.Engine == EngineId.Baidu)
            {
                var start = Stopwatch.GetTimestamp();
                if (gate.NextStart > start)
                    await Task.Delay(Stopwatch.GetElapsedTime(start, gate.NextStart), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (Stopwatch.GetTimestamp() < Volatile.Read(ref gate.RetryAfter))
                    throw new ProviderFailure(Problem.Limit, "服务暂时限流，请稍后再试。");
                gate.NextStart = Stopwatch.GetTimestamp() + (cfg.BaiduAdvanced ? Stopwatch.Frequency / 10 : Stopwatch.Frequency);
            }
        }
        finally { gate.Admission.Release(); }

        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(b.Engine == EngineId.Baidu ? _baiduTimeout : _aiTimeout);
        try
        {
            using var request = ProviderProtocol.Build(b.Engine, b.Account, b.Secret, b.Endpoint, cfg, text, target);
            var start = Stopwatch.GetTimestamp();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            ProviderProtocol.CheckStatus(response);
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            var result = ProviderProtocol.Read(b.Engine, document.RootElement, text, target);
            ResultIntegrity.Check(text, result);
            timeout.Token.ThrowIfCancellationRequested();
            if (test) Volatile.Write(ref gate.RejectedFingerprint, null);
            return new(result, b.Engine, b.Source, Stopwatch.GetElapsedTime(start));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProviderFailure(Problem.Timeout, "请求超时。"); }
        catch (ProviderFailure e)
        {
            if (e.Problem == Problem.Limit)
            {
                var delta = e.RetryAfter ?? TimeSpan.FromSeconds(3);
                long end = Stopwatch.GetTimestamp() + (long)(Math.Clamp(delta.TotalSeconds, 0.001, TimeSpan.FromDays(30).TotalSeconds) * Stopwatch.Frequency);
                long prev;
                do { prev = Volatile.Read(ref gate.RetryAfter); if (prev >= end) break; }
                while (Interlocked.CompareExchange(ref gate.RetryAfter, end, prev) != prev);
            }
            else if (e.Problem == Problem.Credentials) Volatile.Write(ref gate.RejectedFingerprint, b.Fingerprint);
            throw;
        }
        catch (JsonException) { throw new ProviderFailure(Problem.Invalid, "服务未返回有效的翻译数据。"); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { throw new ProviderFailure(Problem.Invalid, "无法确认长文中的公式完整性，请分段后翻译。"); }
        catch (HttpRequestException) { throw new ProviderFailure(Problem.Network, "无法获取服务响应，请检查网络和地址。"); }
        catch (IOException) { throw new ProviderFailure(Problem.Network, "响应读取中断，请稍后再试。"); }
    }

    public void Dispose() => _http.Dispose();
}
