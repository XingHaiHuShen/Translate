using Microsoft.CommandPalette.Extensions;

namespace Translate.Extension;

public enum UiTarget { English, SimplifiedChinese }
public enum UiHomeMode { Hidden, Manual, Automatic, LongText, ChooseDirection }

public sealed record UiHomeQuery(string Text, UiHomeMode Mode, UiTarget? Target);
public sealed record UiTranslation(bool Success, string Text, string EngineId, string Source, string Error);
public sealed record UiEngine(string Id, string Name);

public interface ITranslateUiRuntime
{
    UiHomeQuery InspectHome(string input);
    UiTarget? Detect(string text);
    Task<UiTranslation> TranslateAsync(string text, UiTarget target, string? onlyEngineId, CancellationToken token);
    IReadOnlyList<UiEngine> AvailableEngines { get; }
    IContentPage CreateSettingsPage();
    ICommandResult Copy(string text) => new Microsoft.CommandPalette.Extensions.Toolkit.CopyTextCommand(text).Invoke();
}
