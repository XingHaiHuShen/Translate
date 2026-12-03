using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using Translate.Core;

namespace Translate.Extension;

public sealed record ExtensionConfig
{
    public Guid Revision { get; init; }
    public TranslationSettings Engines { get; init; } = new();
    public bool AutoPreview { get; init; }
    public bool ShortcutEnabled { get; init; }
}

// Only this non-secret snapshot is serialized. Secret updates never enter JSON.
public static class ConfigurationStore
{
    internal static readonly SettingsStore Current = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingHaiHuShen", "PowerToys.Translate"),
        CredentialStore.Read, CredentialStore.Set, new Mutex(false, @"Local\XingHaiHuShen.PowerToys.Translate.Configuration.v1"));

    public static ExtensionConfig Load() => Current.Load();
    public static string? ReadSecret(EngineId engine, string binding) => Current.ReadSecret(engine, binding);
    public static event Action? Changed
    {
        add => Current.Changed += value;
        remove => Current.Changed -= value;
    }
}

// The constructor also allows offline verification with a temporary directory and
// an in-memory credential backend. Runtime paths and backends have no external override.
internal sealed class SettingsStore(string directoryPath, Func<EngineId, string, string?> readSecret,
    Action<EngineId, string, string?> setSecret, Mutex writer)
{
    private readonly object Gate = new();
    private readonly string FilePath = Path.Combine(directoryPath, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private ExtensionConfig? _current;
    private string? _cachedJson;
    internal string? LoadWarning { get; private set; }
    internal event Action? Changed;

    internal ExtensionConfig Load()
    {
        lock (Gate)
        {
            // Both COM activation and the Start menu can own a process. Read the small
            // local file afresh, even if two saves received the same filesystem timestamp.
            // Allow replacement while this process is reading the previous snapshot.
            try
            {
                if (File.Exists(FilePath))
                {
                    using var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(input);
                    var json = reader.ReadToEnd();
                    if (_current != null && _cachedJson == json) return _current;
                    var settings = JsonSerializer.Deserialize<ExtensionConfig>(json, Json);
                    if (settings?.Engines is null) throw new JsonException();
                    _cachedJson = json;
                    LoadWarning = null;
                    return _current = settings;
                }
                if (_current != null && _cachedJson == null && LoadWarning == null) return _current;
                LoadWarning = null;
            }
            catch (FileNotFoundException) { LoadWarning = null; }
            catch (DirectoryNotFoundException) { LoadWarning = null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                LoadWarning = "未能读取原设置。当前采用手动模式。点击保存会用本页设置替换原配置。";
            }
            _cachedJson = null;
            return _current = new();
        }
    }

    internal string? ReadSecret(EngineId engine, string binding)
    {
        lock (Gate)
        {
            // A locked/unavailable vault appears as missing credentials. No insecure fallback.
            try { return readSecret(engine, binding); }
            catch (Win32Exception) { return null; }
        }
    }

    // null = retain, empty = explicitly remove. Changing binding forgets the old key.
    internal ExtensionConfig Save(ExtensionConfig config, Guid expectedRevision, string? baiduChange, string? aiChange)
    {
        lock (Gate)
        {
            bool acquired;
            try { acquired = writer.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new ConfigurationConflict("另一窗口正在保存设置，请稍后再试。");
            try { config = SaveWhileLocked(config, expectedRevision, baiduChange, aiChange); }
            finally { writer.ReleaseMutex(); }
        }
        Changed?.Invoke();
        return config;
    }

    private ExtensionConfig SaveWhileLocked(ExtensionConfig config, Guid expectedRevision,
        string? baiduChange, string? aiChange)
    {
        var previous = Load();
        if (previous.Revision != expectedRevision)
            throw new ConfigurationConflict("设置已更新，请查看当前配置后重新操作。");
        config = config with { Revision = Guid.NewGuid() };
        var updates = new Dictionary<(EngineId Engine, string Binding), string?>();
        void Plan(EngineId id, string? oldBinding, string? binding, string? value)
        {
            if (!string.Equals(oldBinding, binding, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(oldBinding)) updates[(id, oldBinding)] = null;
            if (value == null) return;
            if (string.IsNullOrWhiteSpace(binding))
            {
                if (value.Length > 0) throw new ArgumentException("请先填写服务地址或 APP ID，再保存密钥。");
                return;
            }
            updates[(id, binding)] = value.Length == 0 ? null : value;
        }
        Plan(EngineId.Baidu, previous.Engines.BaiduAppId, config.Engines.BaiduAppId, baiduChange);
        Plan(EngineId.Ai, TranslationService.GetAiOrigin(previous.Engines.AiBaseUrl ?? ""),
            TranslationService.GetAiOrigin(config.Engines.AiBaseUrl ?? ""), aiChange);
        Directory.CreateDirectory(directoryPath);
        string temporary = Path.Combine(directoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        var undo = new Stack<(EngineId Engine, string Binding, string? Value)>();
        try
        {
            var json = JsonSerializer.Serialize(config, Json);
            File.WriteAllText(temporary, json);
            foreach (var (key, value) in updates)
            {
                var before = readSecret(key.Engine, key.Binding);
                setSecret(key.Engine, key.Binding, value);
                undo.Push((key.Engine, key.Binding, before));
            }
            File.Move(temporary, FilePath, true);
            _cachedJson = json;
            _current = config;
            LoadWarning = null;
        }
        catch
        {
            bool restored = true;
            while (undo.TryPop(out var entry))
            {
                try { setSecret(entry.Engine, entry.Binding, entry.Value); }
                catch (Win32Exception) { restored = false; }
            }
            if (!restored) throw new IOException("无法还原部分凭据，请重新填写受影响的密钥。");
            throw;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return config;
    }
}

internal sealed class ConfigurationConflict(string message) : Exception(message);
