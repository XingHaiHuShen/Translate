using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Translate.Extension;
using Translate.Core;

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

        Check(provider.TopLevelCommands() is [{ Title: "翻译", Subtitle: "" }], "one fixed Home command titled 翻译 with an empty subtitle");
        Query("");
        Check(home.Title == "", "empty query hides fallback");

        Query(Original);
        await Task.Delay(680);
        Check(runtime.Calls.IsEmpty && home.Title == "翻译此文本", "manual mode stays local");
        Primary().Invoke(null);
        var original = await runtime.Call(0);
        Primary().Invoke(null);
        Check(runtime.Calls.Count == 1 && runtime.Clipboard == null, "Enter on pending row neither starts a second request nor copies");
        original.Succeed(Reply);
        await Until(() => home.Title == "Done" && home.MoreCommands.Any(c => ((ICommandContextItem)c).Title == "用B重译"));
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
            && home.MoreCommands.Any(c => ((ICommandContextItem)c).Title == "用A重译"));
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
        Check(home.Title == "查看全文", "long input offers full view");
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
        await Until(() => Card(editor).DataJson.Contains("Full reply", StringComparison.Ordinal));
        runtime.AvailableEngines = [new("A", "首选"), new("ai-1", "同域服务"), new("ai-2", "${model}"), new("edge-local", "Edge 本地")];
        var multi = Card(editor);
        var selector = JsonNode.Parse(multi.TemplateJson)!["body"]!.AsArray().Single(e => e?["id"]?.ToString() == "retryEngine")!;
        var fields = JsonNode.Parse(multi.DataJson)!;
        string Resolved(JsonNode? binding) => fields[binding!.ToString()[2..^1]]!.ToString();
        Check(selector["choices"]!.AsArray().Select(c => Resolved(c!["value"])).SequenceEqual(new[]{"ai-1","ai-2","edge-local"})
            && Resolved(selector["choices"]![1]!["title"]) == "${model}" && !multi.TemplateJson.Contains("${model}"),
            "full view lists all alternate instances in priority order and renders custom names literally");
        multi.SubmitForm("""{"retryEngine":"removed-id"}""", """{"action":"retry-selected"}""");
        Check(runtime.Calls.Count == 8, "a removed instance cannot be used by a stale selector");
        multi.SubmitForm("""{"retryEngine":"ai-2"}""", """{"action":"retry-selected"}""");
        var retry = await runtime.Call(8);
        Check(retry.Engine == "ai-2" && retry.Source == fromEditor.Source && retry.Target == fromEditor.Target,
            "retranslation reaches only the chosen AI instance using the same text and direction");
        retry.Fail();
        await Until(() => Card(editor).DataJson.Contains("failed", StringComparison.Ordinal));
        Check(Card(editor).DataJson.Contains("Full reply") && runtime.AvailableEngines[0].Id == "A",
            "unsuccessful multi-instance retranslation preserves prior reply and ordering");
        var originalProfile = EngineProfile.NewAi() with {Name="Stable name", AiBaseUrl="https://before.example"};
        var oldChoice = new UiEngine(originalProfile.Id, originalProfile.Name, Guid.NewGuid(), originalProfile);
        var moved = oldChoice with { Profile = originalProfile with { AiBaseUrl="https://after.example" } };
        Check(!oldChoice.Matches(moved.Revision,moved.Profile) && !oldChoice.Matches(Guid.NewGuid(),originalProfile),
            "even unversioned endpoint edits and same-origin credential revision changes invalidate a rendered choice");
        runtime.AvailableEngines = [new("A","A"), oldChoice, new("edge-local","Edge")];
        var staleFull = Card(editor);
        runtime.AvailableEngines = [new("A","A"), moved, new("edge-local","Edge")];
        int before = runtime.Calls.Count;
        staleFull.SubmitForm(new JsonObject { ["retryEngine"]=oldChoice.Id }.ToJsonString(), """{"action":"retry-selected"}""");
        bool HasStaleNotice(IFormContent f) => JsonNode.Parse(f.DataJson)!.AsObject().Any(pair => pair.Value?.ToString()==UiEngine.ChangedMessage);
        await Until(()=>HasStaleNotice(Card(editor)));
        Check(runtime.Calls.Count == before && Card(editor).DataJson.Contains("Full reply"), "old full-page chooser sends nothing to a replaced endpoint and retains the result");
        var fresh = Card(editor);
        fresh.SubmitForm(new JsonObject { ["retryEngine"]=moved.Id }.ToJsonString(), """{"action":"retry-selected"}""");
        var picked=await runtime.Call(before);
        Check(picked.Selection == moved, "reopening the chooser sends the exact newly displayed profile");
        picked.Succeed("New endpoint answer");

        Query("manual"); Primary().Invoke(null);
        var baseline=await runtime.Call(before + 1);baseline.Succeed("Entry retained");
        await Until(()=>home.Title=="Entry retained" && home.MoreCommands.Any(c=>((ICommandContextItem)c).Title.Contains(moved.Name)));
        var oldMenu=(IInvokableCommand)Action(moved.Name);
        runtime.AvailableEngines=[new("A","A"),moved with {Revision=Guid.NewGuid()},new("edge-local","Edge")];
        oldMenu.Invoke(null);
        await Until(()=>home.Subtitle.Contains(UiEngine.ChangedMessage));
        Check(home.Title=="Entry retained" && runtime.Calls.Count==before+2,
            "old home-menu action rejects the changed settings revision without forwarding source text");
        runtime.AvailableEngines = [new("A", "A"), new("B", "B")];
        const string dictSource = "示例词典";
        string[] bank = ["名词 · 银行、银行机构", "名词 · 河岸、湖岸", "v. 存款", "v. 使飞机倾斜"];
        string bankClipboard = string.Join(Environment.NewLine, bank);
        int start = runtime.Calls.Count;
        Query("bank");
        (await runtime.Call(start)).Dictionary(bank, bankClipboard, dictSource);
        await Until(() => home.Title.Contains("银行") && home.Subtitle.Contains(dictSource));
        Check(home.Title.StartsWith("银行 · 河岸 · 存款", StringComparison.Ordinal) &&
              home.Title.Contains("共 4 条") && !home.Title.Contains("使飞机倾斜"),
            "Home previews several meanings together and signals additional senses");
        Primary().Invoke(null);
        var dictPage = (IContentPage)Action("查看全文");
        var sensesForm = Card(dictPage);
        static string[] PlainRows(IFormContent card)
        {
            var payload = JsonNode.Parse(card.DataJson)!.AsObject();
            return JsonNode.Parse(card.TemplateJson)!["body"]!.AsArray()
                .Where(row => (string?)row?["type"] == "RichTextBlock")
                .Select(row => payload[((string)row!["inlines"]![0]!["text"]!)[2..^1]]!.ToString()).ToArray();
        }
        Check(PlainRows(sensesForm).SequenceEqual(bank), "dictionary full page shows every original sense as its own literal row with POS");
        Check(runtime.Clipboard == bankClipboard, "Home copies every dictionary sense, including the one omitted by the preview");
        sensesForm.SubmitForm("""{"source":"bank","direction":"auto"}""", """{"action":"copy"}""");
        Check(runtime.Clipboard == bankClipboard && runtime.Calls.Count == start + 1,
            "full-page copy reuses the complete multiline dictionary result without a new request");

        sensesForm.SubmitForm("""{"source":"bank","retryEngine":"B","direction":"auto"}""", """{"action":"retry-selected"}""");
        var dictionaryRetry = await runtime.Call(start + 1);
        Check(dictionaryRetry.Selection?.Id == "B" && dictionaryRetry.Source == "bank", "explicit retranslation of a dictionary entry targets only the chosen engine");
        dictionaryRetry.Fail();
        await Until(() => home.Subtitle.Contains("failed"));
        Check(home.Subtitle.Contains(dictSource) && PlainRows(Card(dictPage)).Take(bank.Length).SequenceEqual(bank),
            "failed retranslation retains full dictionary senses and dictionary attribution");
        ((IInvokableCommand)Action("用B重译")).Invoke(null);
        var recovered = await runtime.Call(start + 2);
        recovered.Succeed("另一份译文");
        await Until(() => home.Title == "另一份译文");
        Check(home.Subtitle.Contains("B") && PlainRows(Card(dictPage)).SequenceEqual(["另一份译文"]),
            "successful explicit retranslation replaces dictionary rows with the selected engine's plain translation");

        Query("photosynthesis");
        (await runtime.Call(start + 3)).Dictionary(["n. 光合作用"], "n. 光合作用", dictSource);
        await Until(() => home.Title == "光合作用");
        Check(PlainRows(Card((IContentPage)Action("查看全文"))).SequenceEqual(["n. 光合作用"]),
            "a single-sense entry displays one meaning without invented alternatives");

        Query("longsense");
        var longGloss = new string('词', 17) + "👩‍🔬" + "附加内容";
        (await runtime.Call(start + 4)).Dictionary(["n. " + longGloss, "v. 次义"], "n. " + longGloss + "\nv. 次义", dictSource);
        await Until(() => home.Title.Contains("次义"));
        Check(home.Title == new string('词', 17) + "👩‍🔬… · 次义", "a lengthy first meaning is shortened at a grapheme boundary without hiding the next meaning");

        Query("simulation");
        (await runtime.Call(start + 5)).Succeed("等待输入");
        await Until(() => home.Title == "等待输入");
        Check(PlainRows(Card((IContentPage)Action("查看全文"))).SequenceEqual(["等待输入"]),
            "simulated plain replies retain their text and ordinary full-page rendering");
        await WordRoutingChecks.RunAsync(Check);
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
    public IReadOnlyList<UiEngine> AvailableEngines { get; set; } = [new("A", "A"), new("B", "B")];
    private readonly TestSettings _settings = new();
    public IContentPage CreateSettingsPage() => _settings;
    public ICommandResult Copy(string text) { Copies++; Clipboard = text; return CommandResult.KeepOpen(); }

    public async Task<Pending> Call(int index)
    {
        await Program.Until(() => Calls.Count > index);
        return Calls.ToArray()[index];
    }
    public Task<UiTranslation> TranslateAsync(string text, UiTarget target, UiEngine? selectedEngine, CancellationToken token)
    {
        if (selectedEngine is not null)
        {
            var now = AvailableEngines.FirstOrDefault(e => e.Id == selectedEngine.Id);
            if (now is null || (selectedEngine.Profile is null ? selectedEngine != now : !selectedEngine.Matches(now.Revision,now.Profile)))
                return Task.FromResult(new UiTranslation(false, "", "", "", UiEngine.ChangedMessage));
        }
        var pending = new Pending(text, target, selectedEngine?.Id ?? "A", selectedEngine);
        Calls.Enqueue(pending);
        return pending.Completion.Task;
    }

    private sealed partial class TestSettings : ContentPage
    {
        public override IContent[] GetContent() => [new FormContent { TemplateJson =
            """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"Input.Toggle","id":"enabled","title":"Enable"}]}""" }];
    }
}

internal sealed record Pending(string Source, UiTarget Target, string Engine, UiEngine? Selection = null)
{
    public TaskCompletionSource<UiTranslation> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Succeed(string reply) => Completion.SetResult(new(true, reply, Engine, Engine, ""));
    public void Dictionary(IReadOnlyList<string> senses, string complete, string source) =>
        Completion.SetResult(new UiTranslation(true, complete, "dictionary", source, "") { Senses = senses });
    public void Fail() => Completion.SetResult(new(false, "", Engine, Engine, "failed"));
}
