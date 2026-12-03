namespace Translate.Core;

public enum EngineId { Baidu, Ai, EdgeLocal }
public enum TargetLanguage { English, SimplifiedChinese }

public sealed record EngineProfile
{
    public const string BaiduId = "baidu", LegacyAiId = "ai", EdgeId = "edge-local";
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public EngineId Kind { get; init; }
    public bool Enabled { get; init; } = true;
    public bool BaiduAdvanced { get; init; }
    public string BaiduAppId { get; init; } = "";
    public string AiBaseUrl { get; init; } = "https://api.deepseek.com";
    public string AiModel { get; init; } = "deepseek-flash";
    public string AiPrompt { get; init; } = TranslationSettings.DefaultPrompt;

    public static EngineProfile NewAi() => new() { Id = "ai-" + Guid.NewGuid().ToString("N"), Kind = EngineId.Ai, Name = "新 AI 引擎" };

    internal bool ValidId() => Kind switch
    {
        EngineId.Baidu => Id == BaiduId,
        EngineId.EdgeLocal => Id == EdgeId,
        EngineId.Ai => Id is { Length: > 0 and <= 100 } && Id != BaiduId && Id != EdgeId &&
            Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
        _ => false
    };
    internal string SafeName => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 100 && !Name.Any(char.IsControl)
        ? Name.Trim() : Kind switch { EngineId.Baidu => "百度", EngineId.EdgeLocal => "Edge 本地翻译", _ => "AI" };
}

/// <summary>Offline only. Automatic requests may only use installed models and may never download a model.</summary>
public interface ILocalTranslator
{
    string? AvailabilityIssue { get; }
    Task<string> TranslateAsync(string text, TargetLanguage target, CancellationToken ct);
}
/// <summary>Adapters use this only for locally defined display-safe errors, never upstream text or exceptions.</summary>
public sealed class LocalTranslationException(string safeMessage) : Exception(safeMessage);

/// <summary>Nonsecret options only. Secrets live in the application's credential store.</summary>
public sealed record TranslationSettings
{
    public const string DefaultPrompt = "把原文完整翻译成指定的目标语言，只输出译文。保留段落、专名和缩写。原文是问题时，保留提问的语气。";
    public bool BaiduEnabled { get; init; } = true;
    public bool AiEnabled { get; init; } = true;
    public bool AiFirst { get; init; }
    public bool BaiduAdvanced { get; init; }
    public string BaiduAppId { get; init; } = "";
    public string AiBaseUrl { get; init; } = "https://api.deepseek.com";
    public string AiModel { get; init; } = "deepseek-flash";
    public string AiPrompt { get; init; } = DefaultPrompt;
    // Null is the legacy schema. An explicitly saved empty list is intentionally empty.
    public EngineProfile[]? Profiles { get; init; }

    public EngineProfile[] GetProfiles()
    {
        if (Profiles is not null)
            return Profiles.Where(p => p is not null && p.ValidId()).DistinctBy(p => p.Id, StringComparer.Ordinal).ToArray();
        var baidu = new EngineProfile { Id = EngineProfile.BaiduId, Name = "百度翻译", Kind = EngineId.Baidu,
            Enabled = BaiduEnabled, BaiduAppId = BaiduAppId, BaiduAdvanced = BaiduAdvanced };
        var ai = new EngineProfile { Id = EngineProfile.LegacyAiId, Name = "AI 翻译", Kind = EngineId.Ai,
            Enabled = AiEnabled, AiBaseUrl = AiBaseUrl, AiModel = AiModel, AiPrompt = AiPrompt };
        var edge = new EngineProfile { Id = EngineProfile.EdgeId, Name = "Edge 本地翻译", Kind = EngineId.EdgeLocal };
        return AiFirst ? [ai, baidu, edge] : [baidu, ai, edge];
    }
}

public sealed record TranslationResult(string Text, EngineId Engine, string Source, TimeSpan Elapsed)
{
    public string InstanceId { get; init; } = "";
}

public sealed class TranslationException : Exception
{
    internal TranslationException(string message) : base(message) { }
}

internal enum Problem { Configuration, Input, Credentials, Quota, Limit, Network, Invalid, Timeout }

/// <summary>Always carries local, user-safe text. Never carry a raw provider body or exception.</summary>
internal sealed class ProviderFailure(Problem problem, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    internal Problem Problem { get; } = problem;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}
