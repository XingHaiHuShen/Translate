using System.Text.Json;
using System.Text.Json.Nodes;
using Translate.Core;
using Translate.Extension;

// Exercises the real CmdPal SDK cards and JSON persistence without activating
// CmdPal, touching the Windows credential vault, or contacting a provider.
var temp = Directory.CreateTempSubdirectory("translate-settings-tests-");
string file = Path.Combine(temp.FullName, "settings.json");
using var mutex = new Mutex();
var keys = new Dictionary<(EngineId Id, string Origin), string>();
var store = new SettingsStore(temp.FullName,
    (id, origin) => keys.GetValueOrDefault((id, origin)),
    (id, origin, value) =>
    {
        if (value == null) keys.Remove((id, origin));
        else keys[(id, origin)] = value;
    }, mutex);
// Test credentials are deliberately unreachable from the translation service.
int secretLookups = 0;
using var service = new TranslationService(() => store.Load().Engines, (_, _) =>
{
    Interlocked.Increment(ref secretLookups);
    return null;
});
var page = new EmbeddedSettingsPage(service, store);
var passed = 0;
void Check(bool result, string name)
{
    if (!result) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
    passed++;
}
UiCard Editor() => (UiCard)page.GetContent()[^1];
void Post(UiCard card, string action, object fields) =>
    card.SubmitForm(JsonSerializer.Serialize(fields), JsonSerializer.Serialize(new { action }));
void Navigate(string group) => Post((UiCard)page.GetContent()[0], group, new { });
JsonObject? Password(UiCard card) => JsonNode.Parse(card.TemplateJson)!["body"]!.AsArray()
    .OfType<JsonObject>().SingleOrDefault(x => (string?)x["style"] == "password");
string KeyId() => (string)Password(Editor())!["id"]!;
Dictionary<string,string> Ai(string endpoint, string keyId, string secret = "", string prompt = "测试提示词") => new()
{
    ["enabled"] = "on", ["prompt"] = prompt, ["model"] = "test-model",
    ["endpoint"] = endpoint, [keyId] = secret
};
string CardData() => string.Join("\n", JsonNode.Parse(Editor().DataJson)!.AsObject()
    .Select(x => x.Value?.ToString()));
bool Eventually(Func<bool> check) => SpinWait.SpinUntil(check, TimeSpan.FromSeconds(5));

try
{
    Check(page.Id == "translate.settings" && page.GetContent().Length == 3, "settings render as embedded SDK content");
    Post(Editor(), "save", new { mode = "manual", shortcut = "on", order = "ai" });
    Check(store.Load().ShortcutEnabled && store.Load().Engines.AiFirst, "homepage mode, shortcut and priority save");
    var firstRevision = store.Load().Revision;

    Navigate("baidu");
    Check(Password(Editor()) == null, "new Baidu account requires a saved APP ID before secret entry");
    Post(Editor(), "save", new { account = "synthetic-app", enabled = "on", advanced = "off" });
    var key = KeyId();
    Post(Editor(), "save", new Dictionary<string,string> {
        ["account"]="synthetic-app", ["enabled"]="on", ["advanced"]="off", [key]="synthetic-baidu"
    });
    Check(store.ReadSecret(EngineId.Baidu, "synthetic-app") == "synthetic-baidu", "Baidu key stored by APP ID");

    Navigate("ai");
    var endpoint = store.Load().Engines.AiBaseUrl;
    var origin = TranslationService.GetAiOrigin(endpoint)!;
    var beforeSave = Editor(); key = KeyId();
    Check(!Password(beforeSave)!.ContainsKey("value") && JsonNode.Parse(beforeSave.TemplateJson)!["version"]!.ToString()=="1.5",
        "AI password input uses 1.5 password style and omits value");
    Post(beforeSave, "save", Ai(endpoint, key, "synthetic-ai"));
    Check(store.ReadSecret(EngineId.Ai, origin) == "synthetic-ai" && store.Load().Engines.AiPrompt=="测试提示词", "AI key and prompt save");
    var rendered = Editor();
    Check(KeyId() != key && !rendered.TemplateJson.Contains("synthetic-ai") && !rendered.DataJson.Contains("synthetic-ai")
        && !rendered.StateJson.Contains("synthetic-ai") && !File.ReadAllText(file).Contains("synthetic-ai") && !File.ReadAllText(file).Contains("synthetic-baidu"),
        "stored keys absent from fresh card and JSON, password element replaced");
    Post(beforeSave, "save", Ai(endpoint, key, "stale-value"));
    Check(store.ReadSecret(EngineId.Ai, origin) == "synthetic-ai", "replayed old form cannot replace key");
    const string other = "https://other.invalid";
    Post(Editor(), "save", Ai(other, KeyId(), "old-origin-key"));
    Check(store.Load().Engines.AiBaseUrl == endpoint && store.ReadSecret(EngineId.Ai, other) == null,
        "simultaneous origin and typed key change rejected");
    Post(Editor(), "reset", Ai(endpoint, KeyId()));
    Check(store.Load().Engines.AiPrompt == TranslationSettings.DefaultPrompt, "restore default prompt");
    Post(Editor(), "test-this", Ai(endpoint, KeyId(), "unsaved"));
    Check(Password(Editor()) != null && secretLookups==0, "provider test blocks unsaved key");
    Post(Editor(), "save", Ai(other, KeyId()));
    Check(store.ReadSecret(EngineId.Ai, origin) == null && store.ReadSecret(EngineId.Ai, other) == null,
        "changing origin forgets old key without forwarding it");
    Post(Editor(), "save", Ai(other, KeyId(), "new-origin-key"));
    Post(Editor(), "remove", Ai(other, KeyId()));
    Check(store.ReadSecret(EngineId.Ai, other) == null, "explicit remove clears only selected service");

    Navigate("home");
    var staleEditor = Editor();
    var beforeExternalWrite = store.Load();
    var second = new SettingsStore(temp.FullName, (_,_) => null, (_,_,_)=>{},mutex);
    second.Save(beforeExternalWrite with { ShortcutEnabled=false }, beforeExternalWrite.Revision, null,null);
    Post(staleEditor, "save", new { mode="auto",shortcut="on",order="baidu" });
    Check(!store.Load().ShortcutEnabled && !store.Load().AutoPreview, "stale settings editor cannot overwrite newer revision");
    try { second.Save(store.Load(), firstRevision,null,null); throw new InvalidOperationException("old revision accepted"); }
    catch (ConfigurationConflict) { Check(true, "stale disk write blocked"); }

    Navigate("test");
    Editor().SubmitForm("{}", "{}");
    Check(secretLookups==0, "navigation, saves and empty host submits never start tests");
    Post(Editor(), "test-all", new {});
#if TRANSLATE_SIMULATED
    Check(Eventually(()=>CardData().Contains("模拟版")) && secretLookups==0, "simulated build never probes configured services");
#else
    Check(Eventually(()=>CardData().Contains("跳过") && CardData().Contains("API Key") && CardData().Contains("专用密钥")),
        "explicit test-all reports both missing credentials locally");
    Check(secretLookups==2, "explicit test probed only the two configured engines");
#endif
    Console.WriteLine($"{passed} embedded settings checks passed.");
}
finally
{
    // Only this invocation owns the newly allocated directory and this file.
    try { File.Delete(file); temp.Delete(recursive:false); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
}
