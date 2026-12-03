using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using Microsoft.Win32;
using Translate.Core;

namespace Translate.Extension.EdgeLocal;

/// <summary>Runs the public Microsoft Edge Translator web API in a dedicated browser profile.
/// Each local operation uses a short-lived browser and a private loopback page, with no debugging endpoint.</summary>
public sealed class EdgeTranslator : ILocalTranslator
{
    public static EdgeTranslator Shared { get; } = new(DefaultProfile);
    private static string DefaultProfile
    {
        get
        {
            try { return Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "EdgeLocal"); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "XingHaiHuShen", "Translate", "EdgeLocal");
            }
        }
    }
    private readonly string _profile;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private sealed record Cache(ModelState State, DateTimeOffset Until);
    private Cache? _cache;
    internal EdgeTranslator(string profile) => _profile = profile;

    public string? AvailabilityIssue
    {
        get
        {
            if (LocateEdge() is null) return "请安装 Microsoft Edge 稳定版，再检查语言包。";
            var cache = Volatile.Read(ref _cache);
            return cache is not null && cache.Until > DateTimeOffset.UtcNow && cache.State.NeedsPreparation
                ? NotReady(cache.State) : null;
        }
    }

    public async Task<string> CheckAsync(CancellationToken ct)
    {
        var r = await RunAsync("check", "ez", null, ct).ConfigureAwait(false);
        return r.State.Summary;
    }

    /// <summary>Only a user-invoked preparation action may open this interactive browser page.</summary>
    public async Task<string> PrepareAsync(CancellationToken ct)
    {
        var r = await RunAsync("prepare", "ez", null, ct).ConfigureAwait(false);
        return r.State.Summary;
    }

    public async Task<string> TranslateAsync(string text, TargetLanguage target, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new LocalTranslationException("请输入原文。");
        if (text.Length > 64_000) throw new LocalTranslationException("原文超出 64,000 个 UTF-16 代码单元，请分段翻译。");
        var r = await RunAsync("translate", target == TargetLanguage.SimplifiedChinese ? "ez" : "ze", text, ct).ConfigureAwait(false);
        return r.Code switch
        {
            "translated" => r.Text,
            "not-ready" => throw new LocalTranslationException(NotReady(r.State)),
            "activation" => throw new LocalTranslationException("请在 Edge 本地设置中点击准备所需的语言包。"),
            "empty" => throw new LocalTranslationException("Edge 未返回译文。"),
            _ => throw new LocalTranslationException("本地翻译失败，请检查该方向的语言包。"),
        };
    }

    private static string NotReady(ModelState s) => s.Summary + "。请到 Edge 本地设置检查语言包。";
    private static string? LocateEdge()
    {
        string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)];
        return roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Path.Combine(r, "Microsoft", "Edge", "Application", "msedge.exe")).FirstOrDefault(File.Exists);
    }

    // Microsoft's mandatory UserDataDir policy overrides --user-data-dir. Refuse that case so a
    // managed machine cannot inadvertently start this operation in an ordinary personal profile.
    private static void RequireIsolatedProfile()
    {
        try
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in Environment.Is64BitOperatingSystem ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry32 })
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge", writable: false);
                if (key?.GetValue("UserDataDir") is string path && !string.IsNullOrWhiteSpace(path))
                    throw new LocalTranslationException("Edge 策略固定了配置目录，无法使用独立配置。");
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { throw new LocalTranslationException("无法读取 Edge 配置策略，已停止本地翻译。"); }
    }

    private async Task<BridgeResult> RunAsync(string mode, string direction, string? text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var exe = LocateEdge() ?? throw new LocalTranslationException("未找到 Microsoft Edge 稳定版。");
        RequireIsolatedProfile();
        // Model preparation can take minutes. Other translation calls must remain responsive.
        if (!await _serial.WaitAsync(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false))
            throw new LocalTranslationException("本地引擎正忙，请稍后重试。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(mode == "prepare" ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(23));
        try
        {
            Directory.CreateDirectory(_profile);
            FileStream profileLock;
            try { profileLock = new FileStream(Path.Combine(_profile, "bridge.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new LocalTranslationException("Translate 的 Edge 配置正被占用，请稍后重试。"); }
            using (profileLock)
            using (var page = ProfileOrigin.Open(_profile, mode, direction, text))
            using (var proc = new Process())
            {
                await page.VerifyOwnershipAsync(deadline.Token).ConfigureAwait(false);
                var info = new ProcessStartInfo(exe) { UseShellExecute = false,
                    CreateNoWindow = mode != "prepare", WindowStyle = mode == "prepare" ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true, RedirectStandardError = true };
                info.ArgumentList.Add("--user-data-dir=" + Path.Combine(_profile, "Profile"));
                info.ArgumentList.Add("--no-first-run");
                if (mode == "prepare") info.ArgumentList.Add("--app=" + page.Address);
                else
                {
                    info.ArgumentList.Add("--headless");
                    info.ArgumentList.Add("--dump-dom");
                    info.ArgumentList.Add(page.Address);
                }
                proc.StartInfo = info;
                if (!proc.Start()) throw new LocalTranslationException("无法启动 Microsoft Edge。");
                var stdout = proc.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                var stderr = proc.StandardError.BaseStream.CopyToAsync(Stream.Null);
                var exited = proc.WaitForExitAsync();
                try
                {
                    var first = await Task.WhenAny(page.Answer, exited).WaitAsync(deadline.Token).ConfigureAwait(false);
                    if (first == exited && !page.Answer.IsCompleted)
                        throw new LocalTranslationException(mode == "prepare" ? "准备页已关闭，可重新检查语言包。" : "Edge 未响应，请检查浏览器安装和管理策略。");
                    var answer = await page.Answer.ConfigureAwait(false);
                    Volatile.Write(ref _cache, new Cache(answer.State, DateTimeOffset.UtcNow.AddMinutes(1)));
                    return answer;
                }
                finally
                {
                    // Only this instance of Edge, using this operation's isolated profile, is closed.
                    if (!page.Answer.IsCompleted) page.Dispose();
                    if (!proc.HasExited)
                    {
                        if (mode == "prepare") proc.CloseMainWindow();
                        try { await exited.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                        catch (TimeoutException)
                        {
                            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
                            await exited.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                        }
                    }
                    try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException) { }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new LocalTranslationException("Edge 响应超时，请重试。"); }
        catch (Exception e) when (e is HttpListenerException or System.Net.Http.HttpRequestException or IOException or Win32Exception or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        { throw new LocalTranslationException("Edge 本地连接失败，请检查浏览器、配置目录和本机端口。"); }
        finally { _serial.Release(); }
    }
}
