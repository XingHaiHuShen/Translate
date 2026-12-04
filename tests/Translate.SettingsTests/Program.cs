using System.Text.Json;
using System.Text.Json.Nodes;
using Translate.Core;
using Translate.Extension;

// The only storage is this invocation's temporary directory and in-memory vault.
// The service cannot obtain cloud keys and uses a synthetic Edge adapter.
var temp = Directory.CreateTempSubdirectory("translate-settings-tests-");
var file = Path.Combine(temp.FullName, "settings.json");
using var mutex = new Mutex();
var keys = new Dictionary<(EngineId, string), string>();
const string oldOrigin = "https://api.deepseek.com", otherOrigin = "https://other.invalid";
keys[(EngineId.Ai, oldOrigin)] = "old-synthetic-key";
var store = new SettingsStore(temp.FullName, (e, b) => keys.GetValueOrDefault((e, b)), (e, b, v) => { if (v == null) keys.Remove((e, b)); else keys[(e, b)] = v; }, mutex);
int reads = 0, checks = 0, preparations = 0, passed = 0;
var local = new TestLocal();
using var service = new TranslationService(() => store.Load().Engines, (_, _) => { Interlocked.Increment(ref reads); return null; }, local);
var page = new EmbeddedSettingsPage(service, store,
    _ => { Interlocked.Increment(ref checks); return Task.FromResult("Test runtime available"); },
    _ => { Interlocked.Increment(ref preparations); return Task.FromResult("Test preparation complete"); });
void Check(bool result, string message) { if (!result) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); passed++; }
bool Wait(Func<bool> predicate) => SpinWait.SpinUntil(predicate, TimeSpan.FromSeconds(5));
UiCard Nav() => (UiCard)page.GetContent()[0];
UiCard Edit() => (UiCard)page.GetContent()[^1];
JsonObject Data(UiCard c) => JsonNode.Parse(c.DataJson)!.AsObject();
JsonObject Template(UiCard c) => JsonNode.Parse(c.TemplateJson)!.AsObject();
JsonArray ExpandedBody(UiCard c) => JsonNode.Parse(new AdaptiveCards.Templating.AdaptiveCardTemplate(c.TemplateJson)
    .Expand(c.DataJson))!["body"]!.AsArray();
string Text(UiCard c) => string.Join("\n", Data(c).Select(x => x.Value?.ToString()));
string Notice() => Data(Nav())["notice"]?.ToString() ?? "";
IEnumerable<JsonObject> Nodes(JsonNode? node)
{
    if (node is JsonObject obj) { yield return obj; foreach (var child in obj) foreach (var item in Nodes(child.Value)) yield return item; }
    else if (node is JsonArray arr) foreach (var child in arr) foreach (var item in Nodes(child)) yield return item;
}
Dictionary<string, string> Form(UiCard c)
{
    var data = Data(c); var fields = new Dictionary<string, string>();
    foreach (var n in Nodes(Template(c)).Where(n => n["type"]?.ToString().StartsWith("Input.") == true))
    {
        if (n["id"]?.ToString() is not { } id) continue;
        var value = n["value"]?.ToString() ?? "";
        if (value.StartsWith("${") && value.EndsWith('}')) value = data[value[2..^1]]?.ToString() ?? "";
        fields[id] = value;
    }
    return fields;
}
string Key() => Form(Edit()).Keys.Single(x => x.StartsWith("newKey"));
void Send(UiCard c, string action, params (string Id, string Value)[] changes)
{
    var fields = Form(c); foreach (var (id, value) in changes) fields[id] = value;
    c.SubmitForm(JsonSerializer.Serialize(fields), JsonSerializer.Serialize(new { action }));
}
void Group(string section) => Send(Nav(), section);
EngineProfile[] Profiles() => store.Load().Engines.GetProfiles();
EngineProfile ById(string id) => Profiles().Single(p => p.Id == id);
string[] Order() => Profiles().Select(p => p.Id).ToArray();
string? Credential(string id) { var p = ById(id); return store.ReadSecret(p.Kind, TranslationService.CredentialBinding(p)!); }

try
{
    // A real v1 file: no Profiles property, a non-default order, and a legacy
    // credential stored under the historical origin-only target.
    File.WriteAllText(file, """{"Engines":{"AiFirst":true,"AiModel":"legacy-model","BaiduAppId":"12345"}}""");
    Check(Order().SequenceEqual(["ai", "baidu", "edge-local"]) && ById("ai").AiModel == "legacy-model" && Credential("ai") == "old-synthetic-key", "legacy settings and key migrate with Edge last");
    Check(page.GetContent().Length == 2 && Data(Nav())["hasNotice"]!.GetValue<bool>() == false && Nodes(Template(Nav())).Any(x => x["$when"]?.ToString() == "${hasNotice}"), "empty notice has no card or visible element");
    int initialBlocks = ExpandedBody(Nav()).Count;
    Check(ExpandedBody(Nav()).All(n => !string.IsNullOrWhiteSpace(n?["text"]?.ToString())),
        "host template expansion removes the empty status block entirely");
    Check(Form(Edit())["dictionary"] == "on" && store.Load().DictionaryEnabled, "legacy settings default to local word lookup");
    Send(Edit(), "up/edge-local", ("mode", "auto"), ("shortcut", "on"), ("dictionary", "off"));
    Check(Order().SequenceEqual(["ai", "edge-local", "baidu"]) && !store.Load().AutoPreview && !store.Load().ShortcutEnabled && store.Load().DictionaryEnabled, "row movement persists only priority");
    Check(Form(Edit())["mode"] == "auto" && Form(Edit())["shortcut"] == "on" && Form(Edit())["dictionary"] == "off", "unsaved homepage draft survives immediate reorder");
    Send(Edit(), "move", ("moveId", "baidu"), ("movePosition", "1"));
    Check(Order().SequenceEqual(["baidu", "ai", "edge-local"]), "direct position changes arbitrarily ordered list");
    Send(Edit(), "save"); Check(store.Load().AutoPreview && store.Load().ShortcutEnabled && !store.Load().DictionaryEnabled, "homepage draft including word lookup saved on explicit submit");
    Check(JsonNode.Parse(File.ReadAllText(file))!["Engines"]!["Profiles"]!.AsArray().Count == 3 && Credential("ai") == "old-synthetic-key", "explicit save persists upgraded schema and preserves v1 key");

    Check(Wait(() => Notice() == "已保存。") && ExpandedBody(Nav()).Count == initialBlocks + 1
        && ExpandedBody(Nav()).Last()!["text"]!.ToString() == "已保存。", "successful save adds one inline text block");
    Group("baidu");
    Check(Wait(() => Notice().Length == 0) && ExpandedBody(Nav()).Count == initialBlocks, "clearing the notice collapses its space again");
    Send(Edit(), "save", (Key(), "synthetic-baidu-key"));
    Check(Credential("baidu") == "synthetic-baidu-key", "Baidu key remains bound to APP ID");

    Group("ai"); var oldCard = Edit(); var oldKey = Key();
    var password = Nodes(Template(oldCard)).Single(n => n["style"]?.ToString() == "password");
    Check(!password.ContainsKey("value") && Template(oldCard)["version"]!.ToString() == "1.5", "password control never prefills saved key");
    Send(oldCard, "save", ("name", "DeepSeek daily"), (oldKey, "first-synthetic-key"), ("prompt", "custom A"));
    Check(ById("ai").Name == "DeepSeek daily" && Credential("ai") == "first-synthetic-key" && Key() != oldKey, "renaming a profile and rotating its key preserves ID, resets field");
    Send(oldCard, "save", (oldKey, "stale-synthetic-key"));
    Check(Credential("ai") == "first-synthetic-key", "replayed form cannot change key");
    Send(Edit(), "add-ai");
    var extra = Profiles().Single(p => p.Kind == EngineId.Ai && p.Id != "ai").Id;
    Check(!ById(extra).Enabled && Credential(extra) == null && Order()[^1] == "edge-local", "new AI is separately named, disabled and inserted before last local fallback");
    Send(Edit(), "save", ("name", "Second"), ("model", "second-model"), ("prompt", "custom B"), ("enabled", "on"), (Key(), "second-synthetic-key"));
    Check(Credential(extra) == "second-synthetic-key" && Credential("ai") == "first-synthetic-key" && ById(extra).AiModel == "second-model", "same-origin AI credentials and models stay independent");
    Check(!File.ReadAllText(file).Contains("synthetic-key") && !Edit().TemplateJson.Contains("second-synthetic-key") && !Edit().DataJson.Contains("second-synthetic-key") && !Edit().StateJson.Contains("second-synthetic-key"), "no secret leaks to card, state or JSON");
    var dirty = Edit(); Send(dirty, "test-this", (Key(), "unsaved-key"));
    Check(Wait(() => Notice().Contains("先保存")) && ReferenceEquals(dirty, Edit()) && reads == 0, "validation shows inline notice without replacing unsaved inputs or testing");
    Send(Edit(), "save", ("endpoint", otherOrigin), (Key(), "wrong-binding"));
    Check(ById(extra).AiBaseUrl == oldOrigin && Credential(extra) == "second-synthetic-key", "address and typed key change rejected together");
    Send(Edit(), "save", ("endpoint", otherOrigin));
    Check(Credential(extra) == null && Credential("ai") == "first-synthetic-key", "origin change clears only the selected instance's key");
    Send(Edit(), "save", (Key(), "new-origin-synthetic-key")); Send(Edit(), "reset");
    Check(ById(extra).AiPrompt == TranslationSettings.DefaultPrompt && ById("ai").AiPrompt == "custom A", "prompt reset is instance-specific");
    Send(Edit(), "remove"); Check(Credential(extra) == null && Credential("ai") == "first-synthetic-key", "removing a key leaves sibling alone");
    Send(Edit(), "save", (Key(), "to-delete-synthetic-key"));
    Send(Edit(), "select-ai", ("selectedAi", "ai")); Check(Form(Edit())["name"] == "DeepSeek daily", "profile picker switches editor by stable ID");
    Send(Edit(), "select-ai", ("selectedAi", extra)); Send(Edit(), "delete"); Check(Profiles().Any(p => p.Id == extra), "delete waits for confirmation");
    Send(Edit(), "delete-confirm"); Check(Profiles().All(p => p.Id != extra) && !keys.Values.Contains("to-delete-synthetic-key") && Credential("ai") == "first-synthetic-key", "confirmed deletion removes only selected profile and credential");

    Group("home"); var stale = Edit(); var prior = store.Load();
    var second = new SettingsStore(temp.FullName, (_, _) => null, (_, _, _) => { }, mutex);
    second.Save(prior with { AutoPreview = false }, prior.Revision);
    Send(stale, "save", ("mode", "auto")); Check(!store.Load().AutoPreview, "stale editor cannot overwrite a newer revision");

    Group("edge"); Check(reads == 0 && checks == 0 && preparations == 0, "opening settings never checks, prepares or tests services");
    Send(Edit(), "edge-check");
#if TRANSLATE_SIMULATED
    Check(Wait(()=>Text(Edit()).Contains("模拟版"))&&checks==0,"simulated build skips Edge runtime checks");
    Send(Edit(),"edge-prepare");Check(preparations==0,"simulated build skips language downloads");
#else
    Check(Wait(() => Text(Edit()).Contains("Test runtime available")) && checks == 1, "explicit Edge status uses injected device check");
    Send(Edit(), "edge-prepare"); Check(Wait(() => Text(Edit()).Contains("Test preparation complete")) && preparations == 1, "only explicit preparation calls model setup");
#endif
    Group("test"); Edit().SubmitForm("{}", "{}");
    Check(reads == 0 && local.Calls == 0, "ordinary rendering and empty host submissions never translate");
    Send(Edit(), "test-one", ("testId", "edge-local"));
#if TRANSLATE_SIMULATED
    Check(Wait(()=>Text(Edit()).Contains("模拟版"))&&reads==0&&local.Calls==0,"simulated test button does not contact providers");
#else
    Check(Wait(() => Text(Edit()).Contains("mock local result")) && local.Calls == 1 && reads == 0, "test one targets only selected local instance");
    Send(Edit(), "test-all"); Check(Wait(() => Text(Edit()).Contains("跳过") && Text(Edit()).Contains("mock local result")) && local.Calls == 2 && reads == 2, "all-enabled test includes local and reports missing cloud credentials");
#endif
    const string broken = "{broken: corrupt configuration";
    File.WriteAllText(file, broken);
    var disabled = store.Load();
    Check(store.LoadWarning != null && !disabled.AutoPreview && !disabled.ShortcutEnabled &&
        disabled.Engines.GetProfiles().All(p => !p.Enabled), "damaged settings force manual mode and disable every destination");
    int probes = 0;
    using (var isolated = new TranslationService(() => store.Load().Engines, (e, b) => { probes++; return keys.GetValueOrDefault((e, b)); }, local))
    {
        try { isolated.TranslateAsync("private text", TargetLanguage.English).GetAwaiter().GetResult(); throw new InvalidOperationException("should not translate"); }
        catch (TranslationException) { Check(probes == 0, "previously saved credentials unreachable while settings unreadable"); }
    }
    try { store.Save(disabled, disabled.Revision); throw new InvalidOperationException("overwrote damaged settings"); }
    catch (ConfigurationConflict) { Check(File.ReadAllText(file) == broken, "failed config blocks ordinary writes and preserves original bytes"); }
    Console.WriteLine($"{passed} embedded settings checks passed.");
}
finally
{
    try { File.Delete(file); temp.Delete(recursive: false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

internal sealed class TestLocal : ILocalTranslator
{
    internal int Calls;
    public string? AvailabilityIssue => null;
    public Task<string> TranslateAsync(string text, TargetLanguage target, CancellationToken ct) { Interlocked.Increment(ref Calls); return Task.FromResult("mock local result"); }
}
