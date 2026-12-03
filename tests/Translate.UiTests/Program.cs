using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Translate.Extension;

namespace Translate.UiTests;

// Exercises the same SDK interface objects used by the host. No credentials, network,
// installed package, desktop interaction or access to the real clipboard are required.
internal static class Program
{
    private static int _passed;
    private const string Original = "manual";
    private const string Reply = "Done\n末段 ${temperature} + 2";

    private static async Task Main()
    {
        var runtime = new TestRuntime();
        using var provider = new TranslateCommandsProvider(runtime);
        var home = provider.FallbackCommands().Single();

        void Query(string text) => home.FallbackHandler.UpdateQuery(text);
        IInvokableCommand Primary() => (IInvokableCommand)home.Command;
        ICommand Action(string text) => ((ICommandContextItem)home.MoreCommands.Single(
            c => ((ICommandContextItem)c).Title.Contains(text, StringComparison.Ordinal))).Command;
        static IFormContent Card(IContentPage page) => (IFormContent)page.GetContent().Single();

        Check(provider.TopLevelCommands() is [{ Title: "翻译" }], "one fixed Home command");
        Query("");
        Check(home.Title == "", "empty query hides fallback");

        Query(Original);
        await Task.Delay(680);
        Check(runtime.Calls.IsEmpty && home.Title == "翻译这段文字", "manual mode stays local");
        Primary().Invoke(null);
        var original = await runtime.Call(0);
        Primary().Invoke(null);
        Check(runtime.Calls.Count == 1 && runtime.Clipboard == null, "Enter on pending row neither starts a second request nor copies");
        original.Succeed(Reply);
        await Until(() => home.Title == "Done" && home.MoreCommands.Any(c => ((ICommandContextItem)c).Title == "用B重译这一次"));
        var oldCopy = Primary();
        var full = (IContentPage)Action("查看全文");
        var form = Card(full);
        var data = JsonNode.Parse(form.DataJson)!.AsObject();
        Check(data.Any(v => v.Value?.ToString() == Reply), "full view receives complete literal reply including final formula");
        Check(!form.TemplateJson.Contains("temperature", StringComparison.Ordinal), "literal formula stays outside executable card template");
        form.SubmitForm("""{"source":"manual","direction":"auto"}""", """{"action":"submit"}""");
        form.SubmitForm("""{"source":"manual","direction":"auto"}""", """{"action":"copy"}""");
        Check(runtime.Calls.Count == 1 && runtime.Clipboard == Reply, "unchanged full view and copy reuse the same reply");

        ((IInvokableCommand)Action("重译")).Invoke(null);
        var alternate = await runtime.Call(1);
        Check(alternate.Engine == "B" && alternate.Source == Original && alternate.Target == original.Target, "explicit alternate receives original source and direction");
        alternate.Succeed("Alternate");
        await Until(() => home.Title == "Alternate" && home.Subtitle.Contains("B")
            && home.MoreCommands.Any(c => ((ICommandContextItem)c).Title == "用A重译这一次"));
        ((IInvokableCommand)Action("重译")).Invoke(null);
        var failed = await runtime.Call(2);
        failed.Fail();
        await Until(() => home.Subtitle.Contains("failed", StringComparison.Ordinal));
        Check(home.Title == "Alternate" && home.Subtitle.Contains("B"), "failed retranslation preserves last successful result and attribution");

        Query("auto1"); Query("auto2");
        int copies = runtime.Copies;
        oldCopy.Invoke(null);
        Check(runtime.Copies == copies, "outdated copy command cannot touch clipboard");
        var auto = await runtime.Call(3);
        Check(auto.Source == "auto2" && runtime.Calls.All(c => c.Source != "auto1"), "superseded debounce does not send");
        Query("auto3");
        var latest = await runtime.Call(4);
        latest.Succeed("Latest"); await Until(() => home.Title == "Latest");
        auto.Succeed("Outdated"); // Fake intentionally ignores cancellation.
        await Task.Delay(40);
        Primary().Invoke(null);
        Check(home.Title == "Latest" && runtime.Clipboard == "Latest", "late response cannot replace current title or copied result");

        Query("long");
        Check(home.Title == "查看全文并翻译", "long input offers full view");
        var longForm = Card((IContentPage)home.Command);
        Check(runtime.Calls.Count == 5, "opening the long draft creates zero requests");
        longForm.SubmitForm("""{"source":"long","direction":"auto"}""", """{"action":"submit"}""");
        var longCall = await runtime.Call(5);
        longCall.Succeed("Long reply"); await Until(() => home.Title == "Long reply");

        Query("mixed");
        Check(runtime.Calls.Count == 6 && home.Title == "选择翻译方向", "ambiguous input asks for a target locally");
        ((IInvokableCommand)Action("译成英文")).Invoke(null);
        var mixed = await runtime.Call(6);
        Check(mixed.Target == UiTarget.English, "chosen target takes precedence over detection");
        mixed.Succeed("English result"); await Until(() => home.Title == "English result");
        var mixedForm = Card((IContentPage)Action("查看全文"));
        mixedForm.SubmitForm("""{"source":"mixed","direction":"en"}""", """{"action":"copy"}""");
        Check(runtime.Calls.Count == 7 && runtime.Clipboard == "English result", "opening full view preserves chosen direction and result");

        var nativeSettings = provider.Settings!.SettingsPage;
        Check(ReferenceEquals(nativeSettings, runtime.CreateSettingsPage())
              && ReferenceEquals(nativeSettings, provider.GetCommand("translate.settings"))
              && ReferenceEquals(nativeSettings, Action("设置"))
              && Card(nativeSettings).TemplateJson.Contains("Input.Toggle", StringComparison.Ordinal),
            "host extension settings and Home menu expose actual native configuration inputs");
        var settingsLink = JsonNode.Parse(Card(full).TemplateJson)!["actions"]!.AsArray()
            .Single(a => a?["type"]?.ToString() == "Action.OpenUrl");
        Check(settingsLink?["url"]?.ToString().StartsWith("x-cmdpal://settings/extension", StringComparison.Ordinal) == true,
            "full editor links to PowerToys settings without starting a separate configuration window");
        var editor = (IContentPage)provider.TopLevelCommands()[0].Command;
        var reentrant = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.ItemsChanged += (_, _) =>
            reentrant.TrySetResult(Task.Run(() => editor.GetContent()).Wait(TimeSpan.FromSeconds(2)));
        Card(editor).SubmitForm("""{"source":"full edit","direction":"auto"}""", """{"action":"submit"}""");
        var fromEditor = await runtime.Call(7);
        Check(await reentrant.Task.WaitAsync(TimeSpan.FromSeconds(4)), "host can synchronously fetch the form from another thread during refresh");
        fromEditor.Succeed("Full reply");
        Console.WriteLine($"{_passed} UI contract checks passed.");
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine($"PASS {++_passed}: {label}");
    }

    internal static async Task Until(Func<bool> condition)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(10, budget.Token);
    }
}

internal sealed class TestRuntime : ITranslateUiRuntime
{
    public ConcurrentQueue<Pending> Calls { get; } = new();
    public int Copies { get; private set; }
    public string? Clipboard { get; private set; }

    public UiHomeQuery InspectHome(string text) => new(text, text switch
    {
        "" => UiHomeMode.Hidden, "manual" => UiHomeMode.Manual, "long" => UiHomeMode.LongText,
        "mixed" => UiHomeMode.ChooseDirection, _ => UiHomeMode.Automatic,
    }, Detect(text));
    public UiTarget? Detect(string text) => text == "mixed" ? null : UiTarget.SimplifiedChinese;
    public IReadOnlyList<UiEngine> AvailableEngines { get; } = [new("A", "A"), new("B", "B")];
    private readonly TestSettings _settings = new();
    public IContentPage CreateSettingsPage() => _settings;
    public ICommandResult Copy(string text) { Copies++; Clipboard = text; return CommandResult.KeepOpen(); }

    public async Task<Pending> Call(int index)
    {
        await Program.Until(() => Calls.Count > index);
        return Calls.ToArray()[index];
    }
    public Task<UiTranslation> TranslateAsync(string text, UiTarget target, string? onlyEngineId, CancellationToken token)
    {
        var pending = new Pending(text, target, onlyEngineId ?? "A");
        Calls.Enqueue(pending);
        return pending.Completion.Task;
    }

    private sealed partial class TestSettings : ContentPage
    {
        public override IContent[] GetContent() => [new FormContent { TemplateJson =
            """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"Input.Toggle","id":"enabled","title":"Enable"}]}""" }];
    }
}

internal sealed record Pending(string Source, UiTarget Target, string Engine)
{
    public TaskCompletionSource<UiTranslation> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Succeed(string reply) => Completion.SetResult(new(true, reply, Engine, Engine, ""));
    public void Fail() => Completion.SetResult(new(false, "", Engine, Engine, "failed"));
}
