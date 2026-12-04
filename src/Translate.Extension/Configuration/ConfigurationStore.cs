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
    public bool DictionaryEnabled { get; init; } = true;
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
            // Open directly: File.Exists can return false for an inaccessible file.
            try
            {
                using var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(input);
                var json = reader.ReadToEnd();
                if (_current != null && _cachedJson == json) return _current;
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty(nameof(ExtensionConfig.Engines), out var engines) ||
                    engines.ValueKind != JsonValueKind.Object) throw new JsonException();
                var settings = document.RootElement.Deserialize<ExtensionConfig>(Json);
                if (settings?.Engines is null) throw new JsonException();
                _cachedJson = json;
                LoadWarning = null;
                return _current = settings;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                LoadWarning = $"设置读取失败，所有引擎已停用。请先备份 {FilePath}，修复或移走原文件后重新打开设置。";
                _cachedJson = null;
                return _current = new ExtensionConfig
                {
                    Engines = new TranslationSettings
                    { Profiles = new TranslationSettings().GetProfiles().Select(p => p with { Enabled = false }).ToArray() }
                };
            }
            if (_current != null && _cachedJson == null && LoadWarning == null) return _current;
            LoadWarning = null;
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
    internal ExtensionConfig Save(ExtensionConfig config, Guid expectedRevision, string? secretProfileId = null, string? secretChange = null)
    {
        lock (Gate)
        {
            bool acquired;
            try { acquired = writer.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new ConfigurationConflict("另一窗口正在保存，请稍后再试。");
            try { config = SaveWhileLocked(config, expectedRevision, secretProfileId, secretChange); }
            finally { writer.ReleaseMutex(); }
        }
        Changed?.Invoke();
        return config;
    }

    private ExtensionConfig SaveWhileLocked(ExtensionConfig config, Guid expectedRevision,
        string? secretProfileId = null, string? secretChange = null)
    {
        var previous = Load();
        if (LoadWarning != null) throw new ConfigurationConflict(LoadWarning);
        if (previous.Revision != expectedRevision)
            throw new ConfigurationConflict("设置已更新，请核对后重试。");
        var profiles = config.Engines.GetProfiles();
        // Normalize the legacy schema on the next explicit save. Do not duplicate
        // removed profiles' old endpoints/prompts in legacy properties.
        config = config with { Revision = Guid.NewGuid(), Engines = new TranslationSettings { Profiles = profiles } };
        var updates = new Dictionary<(EngineId Engine, string Binding), string?>();
        var retained = profiles.Select(p => (p.Kind, Binding: TranslationService.CredentialBinding(p)))
            .Where(x => x.Binding != null).ToHashSet();
        foreach (var old in previous.Engines.GetProfiles())
        {
            var binding = TranslationService.CredentialBinding(old);
            if (binding != null && !retained.Contains((old.Kind, binding))) updates[(old.Kind, binding)] = null;
        }
        if (secretChange != null)
        {
            var p = profiles.SingleOrDefault(p => p.Id == secretProfileId);
            var binding = p == null ? null : TranslationService.CredentialBinding(p);
            if (p == null || binding == null) throw new ArgumentException("请先保存账号或服务地址。");
            updates[(p.Kind, binding)] = secretChange.Length == 0 ? null : secretChange;
        }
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
            if (!restored) throw new IOException("部分密钥未能恢复，请重新填写。");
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
