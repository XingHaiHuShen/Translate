using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace Translate.Extension;

public sealed partial class TranslateCommandsProvider : CommandProvider
{
    private readonly TranslationFallback _home;
    private readonly TranslationPage _page;
    private readonly IContentPage _settings;
    private readonly ICommandItem[] _commands;

    public TranslateCommandsProvider(ITranslateUiRuntime runtime)
    {
        Id = "translate";
#if TRANSLATE_SIMULATED
        DisplayName = "Translate (Local Simulation)";
#else
        DisplayName = "Translate";
#endif
        Icon = new IconInfo("\uE775");
        _settings = runtime.CreateSettingsPage();
        if (_settings is Command settingsCommand) settingsCommand.Id = "translate.settings";
        _page = new TranslationPage(runtime, new TranslationSession(runtime, "", null))
            { Id = "translate.open", Name = "打开", Title = "中英全文翻译" };
        _home = new TranslationFallback(runtime);
        _commands = [new CommandItem(_page) { Title = "翻译", Subtitle = "Translate · 简体中文与英文互译", Icon = Icon,
            MoreCommands = [new CommandContextItem(_settings) { Title = "翻译设置与测速" }] }];
        Settings = new ExtensionSettingsLink(_settings);
    }

    public void ResetHome() => _home.Reset();
    public override ICommandItem[] TopLevelCommands() => _commands;
    public override IFallbackCommandItem[] FallbackCommands() => [_home];
    public override ICommand? GetCommand(string id) => id == _page.Id ? _page : id == "translate.settings" ? _settings : null;
    public override void Dispose() { _home.Reset(); base.Dispose(); }
}
