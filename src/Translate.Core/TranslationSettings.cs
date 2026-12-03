namespace Translate.Core;

public enum EngineId { Baidu, Ai }
public enum TargetLanguage { English, SimplifiedChinese }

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
}

public sealed record TranslationResult(string Text, EngineId Engine, string Source, TimeSpan Elapsed);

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
