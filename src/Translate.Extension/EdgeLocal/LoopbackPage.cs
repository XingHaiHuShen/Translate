using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Translate.Extension.EdgeLocal;

internal sealed record ModelState(string Ez, string Ze)
{
    internal bool NeedsPreparation => Ez != "available" && Ze != "available";
    internal string Summary => $"英文 → 简体中文：{Describe(Ez)}，简体中文 → 英文：{Describe(Ze)}";
    internal static string Describe(string state) => state switch
    { "available" => "已就绪", "downloadable" => "待下载", "downloading" => "下载中", "missing" => "当前 Edge 不支持", _ => "不可用" };
}
internal sealed record BridgeResult(ModelState State, string Code, string Text);

/// <summary>A one-job HTTP.sys endpoint. It binds only to the numeric loopback address and accepts
/// requests only for this unguessable capability. No files, logs or URLs contain source text.</summary>
internal sealed class LoopbackPage : IDisposable
{
    private readonly HttpListener _server;
    private readonly string _origin, _path, _nonce, _mode, _direction, _html;
    private readonly string _proofPath = "/ownership/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly string _proofValue = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private static readonly HttpClient Probe = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(3) };
    private readonly string? _text;
    private int _inputRead, _disposed;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<BridgeResult> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<BridgeResult> Answer => _answer.Task;
    internal string Address => _origin + _path;
    internal async Task VerifyOwnershipAsync(CancellationToken token)
    {
        // Even if the URL namespace was contested between checking and binding, verify the server
        // that will receive navigation before disclosing the separate, one-use job capability.
        using var reply = await Probe.GetAsync(_origin + _proofPath, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode || reply.Content.Headers.ContentLength != _proofValue.Length)
            throw new IOException("Loopback ownership check failed.");
        using var body = await reply.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var proof = new byte[_proofValue.Length];
        await body.ReadExactlyAsync(proof, token).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(proof) != _proofValue)
            throw new IOException("Loopback ownership check failed.");
    }
    private const int MaxBodyBytes = 2 * 1024 * 1024;

    internal LoopbackPage(string mode, string direction, string? text, int? fixedPort = null)
    {
        _mode = mode; _direction = direction; _text = text;
        _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _path = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) + "/";
        using var stream = typeof(LoopbackPage).Assembly.GetManifestResourceStream("Translate.EdgeLocal.bridge.html")
            ?? throw new InvalidOperationException("Missing local bridge.");
        using var reader = new StreamReader(stream);
        _html = reader.ReadToEnd().Replace("__NONCE__", _nonce).Replace("__MODE__", mode).Replace("__DIRECTION__", direction);
        // HttpListener has no port-zero support. Allow another process to win an ephemeral-port race
        // and retry. Never launch the browser until our listener actually owns the selected endpoint.
        for (int n = 0; ; n++)
        {
            int port;
            if (fixedPort is { } saved) port = saved;
            else
            {
                using var reserve = new TcpListener(IPAddress.Loopback, 0);
                reserve.Start();
                port = ((IPEndPoint)reserve.LocalEndpoint).Port;
            }
            _origin = $"http://127.0.0.1:{port}";
            var l = new HttpListener { IgnoreWriteExceptions = true }; l.Prefixes.Add(_origin + "/");
            try { l.Start(); _server = l; break; }
            catch (HttpListenerException) when (fixedPort is null && n < 3) { l.Close(); }
            catch { l.Close(); throw; }
        }
        _ = ListenAsync();
    }

    private async Task ListenAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var ctx = await _server.GetContextAsync().ConfigureAwait(false);
                _ = ServeAsync(ctx);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        { if (!_stop.IsCancellationRequested) _answer.TrySetException(new IOException("Local bridge stopped.")); }
    }

    private async Task ServeAsync(HttpListenerContext c)
    {
        var r = c.Request; var w = c.Response;
        try
        {
            w.KeepAlive = false; w.Headers["Cache-Control"] = "no-store"; w.Headers["X-Content-Type-Options"] = "nosniff";
            w.Headers["Referrer-Policy"] = "no-referrer";
            w.Headers["Content-Security-Policy"] = $"default-src 'none'; script-src 'nonce-{_nonce}'; style-src 'nonce-{_nonce}'; img-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            w.Headers["Permissions-Policy"] = "translator=(self)";
            if (r.Headers["Host"] != _origin[7..] || r.RawUrl is not { } url)
            { w.StatusCode = 404; return; }
            if (r.HttpMethod == "GET" && url == _proofPath) { await WriteAsync(w, _proofValue, "text/plain"); return; }
            if (!url.StartsWith(_path,StringComparison.Ordinal)) { w.StatusCode = 404; return; }
            string route = url[_path.Length..];
            if (r.HttpMethod == "GET" && route == "") { await WriteAsync(w, _html, "text/html; charset=utf-8"); return; }
            // Hold the headless page's load event until asynchronous Translator operations have finished.
            if (r.HttpMethod == "GET" && route == "hold") { await Answer.WaitAsync(_stop.Token); w.StatusCode = 204; return; }
            if (r.HttpMethod != "POST" || r.Headers["Origin"] != _origin ||
                !string.Equals(r.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)) { w.StatusCode = 403; return; }
            if (route is not ("input" or "result") || r.ContentLength64 is < 0 or > MaxBodyBytes) { w.StatusCode = 400; return; }
            byte[] input = new byte[(int)r.ContentLength64];
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); limit.CancelAfter(TimeSpan.FromSeconds(5));
            await r.InputStream.ReadExactlyAsync(input, limit.Token);
            using var doc = JsonDocument.Parse(input); var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object || !ValidState(obj, "ez", out var ez) || !ValidState(obj, "ze", out var ze))
            { w.StatusCode = 400; return; }
            var state = new ModelState(ez, ze);
            if (route == "input")
            {
                if (_mode != "translate" || (_direction == "ez" ? ez : ze) != "available" || _text is null ||
                    Interlocked.Exchange(ref _inputRead, 1) != 0) { w.StatusCode = 403; return; }
                await WriteAsync(w, JsonSerializer.Serialize(new { text = _text }), "application/json"); return;
            }
            string? code = String(obj, "code"), translation = String(obj, "text");
            bool allowed = (_mode,code) switch {
                ("translate", "translated") => Volatile.Read(ref _inputRead) != 0 && !string.IsNullOrWhiteSpace(translation),
                ("translate", "not-ready" or "empty" or "activation" or "failure") => true,
                ("check", "checked" or "failure") => true, ("prepare", "ready" or "checked" or "failure") => true, _ => false };
            if (!allowed) { w.StatusCode = 400; return; }
            w.StatusCode = 204;
            _answer.TrySetResult(new BridgeResult(state, code!, code == "translated" ? translation! : ""));
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or JsonException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        { try { w.StatusCode = 400; } catch (ObjectDisposedException) { } }
        finally { try { w.Close(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { } }
    }

    private static string? String(JsonElement obj, string name) => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    private static bool ValidState(JsonElement obj, string name, out string value)
    { value = String(obj, name) ?? ""; return value is "available" or "downloadable" or "downloading" or "unavailable" or "missing"; }
    private async Task WriteAsync(HttpListenerResponse w, string text, string mime)
    {
        var bytes = Encoding.UTF8.GetBytes(text); w.ContentType = mime; w.ContentLength64 = bytes.Length;
        await w.OutputStream.WriteAsync(bytes, _stop.Token);
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel(); _server.Close(); _answer.TrySetCanceled();
        // Outstanding request handlers may still observe _stop.Token; let the source be collected with them.
    }
}
