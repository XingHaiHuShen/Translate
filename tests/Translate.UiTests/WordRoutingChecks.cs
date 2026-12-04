using Translate.Core;
using Translate.Extension;

namespace Translate.UiTests;

internal static class WordRoutingChecks
{
    // Use the shipping data and routing code. Only the provider is a test double.
    public static async Task RunAsync(Action<bool, string> check)
    {
        var local = new CountingEngine();
        var p = new EngineProfile { Id = EngineProfile.EdgeId, Name = "Test", Kind = EngineId.EdgeLocal };
        var config = new ExtensionConfig { Revision = Guid.NewGuid(), Engines = new() { Profiles = [p] } };
        using var service = new TranslationService(() => config.Engines, (_, _) => throw new InvalidOperationException("Unexpected credential read"), local);
        Task<UiTranslation> Resolve(string s, TargetLanguage target, UiEngine? engine = null) =>
            UiRuntime.ResolveAsync(config, service, s, target, engine, CancellationToken.None);

        var word = await Resolve("bank", TargetLanguage.SimplifiedChinese);
        check(word.Success && word.Senses is { Count: >= 2 } && word.Text == string.Join(Environment.NewLine, word.Senses)
            && word.Text.Contains("银行") && word.Text.Contains("岸") && local.Inputs.Count == 0,
            "shipping lookup returns multiple bank senses without calling an engine");
        var zh = await Resolve("意思", TargetLanguage.English);
        check(zh.Success && zh.Senses is { Count: >= 2 } && zh.Text.Contains("meaning", StringComparison.OrdinalIgnoreCase)
            && local.Inputs.Count == 0, "Chinese dictionary hit returns English senses without calling an engine");
        foreach (var text in new[] { "river bank", "The bank opens at nine.", "qzxqzxj" })
        {
            var result = await Resolve(text, TargetLanguage.SimplifiedChinese);
            check(result.Success && result.Senses is null && local.Inputs[^1] == text, "ordinary translation retains entire input: " + text);
        }
        var selected = new UiEngine(p.Id, p.Name, config.Revision, p);
        var forced = await Resolve("bank", TargetLanguage.SimplifiedChinese, selected);
        check(forced.Senses is null && forced.EngineId == p.Id && local.Inputs.Count == 4,
            "explicit one-time engine selection bypasses dictionary");
        config = config with { DictionaryEnabled = false };
        var disabled = await Resolve("bank", TargetLanguage.SimplifiedChinese);
        check(disabled.Senses is null && disabled.EngineId == p.Id && local.Inputs.Count == 5,
            "turning off word lookup restores normal engine order for single words");
    }

    private sealed class CountingEngine : ILocalTranslator
    {
        internal readonly List<string> Inputs = [];
        public string? AvailabilityIssue => null;
        public Task<string> TranslateAsync(string text, TargetLanguage target, CancellationToken ct)
        {
            Inputs.Add(text);
            return Task.FromResult("测试译文");
        }
    }
}
