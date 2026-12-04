using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Translate.Core;

namespace Translate.Extension;

internal sealed class UiRuntime : ITranslateUiRuntime
{
    internal static readonly TranslationService SharedService = new(() => ConfigurationStore.Load().Engines,
        ConfigurationStore.ReadSecret, EdgeLocal.EdgeTranslator.Shared);
    public UiHomeQuery InspectHome(string input)
    {
#if TRANSLATE_SIMULATED
        var q = InputPolicy.Inspect(input, true, true);
#else
        var settings = ConfigurationStore.Load();
        var q = InputPolicy.Inspect(input, settings.AutoPreview, settings.ShortcutEnabled);
#endif
        return new(q.Text, q.Action switch
        {
            HomeAction.Automatic => UiHomeMode.Automatic, HomeAction.Manual => UiHomeMode.Manual,
            HomeAction.LongText => UiHomeMode.LongText, HomeAction.ChooseDirection => UiHomeMode.ChooseDirection,
            _ => UiHomeMode.Hidden,
        }, FromTarget(q.Target));
    }
    private static UiTarget? FromTarget(TargetLanguage? target) => target switch
    {
        TargetLanguage.SimplifiedChinese => UiTarget.SimplifiedChinese, TargetLanguage.English => UiTarget.English, _ => null,
    };
    public UiTarget? Detect(string text) => FromTarget(InputPolicy.Detect(text));
    public IReadOnlyList<UiEngine> AvailableEngines
    {
        get
        {
#if TRANSLATE_SIMULATED
            return [];
#else
            var current = ConfigurationStore.Load();
            var settings = current.Engines;
            return settings.GetProfiles().Where(p => SharedService.ConfigurationIssue(p.Id, settings) is null)
                .Select(p => new UiEngine(p.Id, p.Name, current.Revision, p)).ToArray();
#endif
        }
    }
    public async Task<UiTranslation> TranslateAsync(string text, UiTarget target, UiEngine? selectedEngine, CancellationToken token)
    {
#if TRANSLATE_SIMULATED
        await Task.Delay(1000, token).ConfigureAwait(false);
        return new(true, "等待输入", "Mock", "本机模拟", "");
#else
        var lang = target == UiTarget.English ? TargetLanguage.English : TargetLanguage.SimplifiedChinese;
        return await ResolveAsync(ConfigurationStore.Load(), SharedService, text, lang, selectedEngine, token).ConfigureAwait(false);
#endif
    }

    internal static async Task<UiTranslation> ResolveAsync(ExtensionConfig current, TranslationService service, string text,
        TargetLanguage lang, UiEngine? selectedEngine, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // A deliberate one-time engine selection always bypasses the dictionary.
        if (selectedEngine is null && current.DictionaryEnabled && WordDictionary.Lookup(text, lang) is { } word)
        {
            token.ThrowIfCancellationRequested();
            return new(true, string.Join(Environment.NewLine, word.Senses), "dictionary.local", word.Source, "") { Senses = word.Senses };
        }
        try
        {
            TranslationResult r;
            if (selectedEngine is null) r = await service.TranslateAsync(text, lang, token).ConfigureAwait(false);
            else
            {
                if (!selectedEngine.Matches(current.Revision, current.Engines.GetProfiles().FirstOrDefault(p => p.Id == selectedEngine.Id)))
                    return new(false, "", "", "", UiEngine.ChangedMessage);
                // Pin the already checked snapshot: a simultaneous second save cannot rewrite the recipient.
                r = await service.OnlySnapshotAsync(selectedEngine.Id, current.Engines, text, lang, token).ConfigureAwait(false);
            }
            return new(true, r.Text, r.InstanceId, r.Source, "");
        }
        catch (TranslationException e) { return new(false, "", "", "", e.Message); }
    }
    private readonly Lazy<IContentPage> _settingsPage = new(() => new EmbeddedSettingsPage(SharedService));
    public IContentPage CreateSettingsPage() => _settingsPage.Value;
}
