using Microsoft.CommandPalette.Extensions;
using Translate.Core;

namespace Translate.Extension;

public enum UiTarget { English, SimplifiedChinese }
public enum UiHomeMode { Hidden, Manual, Automatic, LongText, ChooseDirection }

public sealed record UiHomeQuery(string Text, UiHomeMode Mode, UiTarget? Target);
public sealed record UiTranslation(bool Success, string Text, string EngineId, string Source, string Error)
{
    // Optional dictionary display rows. Text remains the complete clipboard value.
    public IReadOnlyList<string>? Senses { get; init; }
}
// Captured when a button is displayed. Profile contains nonsecret immutable values only.
public sealed record UiEngine(string Id, string Name, Guid Revision = default, EngineProfile? Profile = null)
{
    public bool Matches(Guid revision, EngineProfile? saved) =>
        Profile is not null && saved is not null && Id == saved.Id && Revision == revision && Profile == saved;
    public const string ChangedMessage = "引擎配置已变，请重新选择。原译文已保留。";
}

public interface ITranslateUiRuntime
{
    UiHomeQuery InspectHome(string input);
    UiTarget? Detect(string text);
    Task<UiTranslation> TranslateAsync(string text, UiTarget target, UiEngine? selectedEngine, CancellationToken token);
    IReadOnlyList<UiEngine> AvailableEngines { get; }
    IContentPage CreateSettingsPage();
    ICommandResult Copy(string text) => new Microsoft.CommandPalette.Extensions.Toolkit.CopyTextCommand(text).Invoke();
}
