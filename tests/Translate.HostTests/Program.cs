using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.CommandPalette.Extensions;
using WinRT;

namespace Translate.HostTests;

internal static class Program
{
    private const string SimulationMarker = "Translate (Local Simulation)";

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr result);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint type);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    private static IExtension Activate()
    {
        var clsid = new Guid("4AE17042-8BAF-42D3-9EAA-5122CD5A3C6C");
        var iid = typeof(IExtension).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(in clsid, IntPtr.Zero, 4 /* CLSCTX_LOCAL_SERVER */, in iid, out var ptr));
        try { return MarshalInterface<IExtension>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }

    [MTAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 0 && !(args.Length == 1 && args[0] == "--simulated"))
        {
            Console.Error.WriteLine("Usage: Translate.HostTests [--simulated]");
            return 2;
        }
        bool initialized = false;
        try
        {
            Marshal.ThrowExceptionForHR(RoInitialize(1 /* RO_INIT_MULTITHREADED */));
            initialized = true;
            // The server can be shared with PowerToys. Never call Dispose on the remote extension/provider.
            var extension = Activate();
            var provider = extension.GetProvider(ProviderType.Commands).As<ICommandProvider>();
            Check(provider.Id == "translate", "CLSID activated an out-of-process Translate commands provider");
            var top = provider.TopLevelCommands();
            Check(top is { Length: 1 } && top[0].Title == "翻译", "Exactly one fixed translation entry");
            var entry = top![0];
            Check(entry.Command.As<IContentPage>().GetContent().Length >= 1, "Fixed entry opens a full-text page without submitting input");
            var items = provider.FallbackCommands();
            Check(items is { Length: 1 } && items[0].FallbackHandler is not null, "Exactly one dynamic fallback handler");
            var settings = provider.Settings.SettingsPage;
            InspectSettings(settings);
            // Discovery mode deliberately sends no UpdateQuery call, including no empty update.
            if (args.Length == 0) { Console.WriteLine("Discovery completed without issuing a query."); return 0; }
            Check(provider.DisplayName == SimulationMarker, "Active server identifies itself as the local simulation build; real engines cannot run");
            InspectSimulationSections(settings);
            Simulate(items![0]);
            GC.KeepAlive(extension);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAIL {e.GetType().Name} 0x{e.HResult:X8}: {e.Message}");
            return 1;
        }
        finally { if (initialized) RoUninitialize(); }
    }

    private static void Simulate(IFallbackCommandItem fallback)
    {
        var updater = fallback.FallbackHandler;
        var events = 0;
        // Listen from this process as CmdPal does. Merely polling would miss absent cross-process notifications.
        void Changed(object? sender, IPropChangedEventArgs args) => Interlocked.Increment(ref events);
        fallback.PropChanged += Changed;
        try
        {
            var clock = Stopwatch.StartNew();
            updater.UpdateQuery("Hello");
            Check(fallback.Title.StartsWith("正在翻译", StringComparison.Ordinal), "Hello publishes a pending result row");
            WaitFor(() => fallback.Title == "等待输入", "Hello never produced the mock result");
            Check(clock.Elapsed >= TimeSpan.FromMilliseconds(900), "Local mock has a measurable delay of at least 900 ms");
            Check(fallback.Subtitle.Contains("本机模拟") && fallback.Subtitle.Contains("英文 → 简体中文"), "Completed row identifies the simulated engine and target language");
            InspectPage(fallback, "Hello");

            updater.UpdateQuery("Some other example");
            // Let the older query pass its 600 ms debounce and enter the one-second mock response.
            Thread.Sleep(700);
            var changed = Stopwatch.StartNew();
            updater.UpdateQuery("明天见");
            Check(fallback.Title.StartsWith("正在翻译", StringComparison.Ordinal), "Replacing a pending query resets the row");
            var oldWouldHaveCompleted = TimeSpan.FromMilliseconds(950);
            while (changed.Elapsed < oldWouldHaveCompleted)
            {
                if (fallback.Title == "等待输入") throw new InvalidOperationException("A cancelled query published a stale result.");
                Thread.Sleep(35);
            }
            WaitFor(() => fallback.Title == "等待输入", "Replacement never completed");
            Check(fallback.Subtitle.Contains("简体中文 → 英文"), "Replacement result has the final input's direction");
            InspectPage(fallback, "明天见");
            Check(Volatile.Read(ref events) > 0, "Property changes were delivered to a different process");
        }
        finally
        {
            // Only the explicitly requested simulated path ever mutates query state.
            try { updater.UpdateQuery(""); }
            finally { fallback.PropChanged -= Changed; }
        }
    }

    private static void WaitFor(Func<bool> predicate, string error)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (predicate()) return;
            Thread.Sleep(35);
        }
        throw new TimeoutException(error);
    }

    private static void InspectPage(IFallbackCommandItem fallback, string expectedSource)
    {
        var more = fallback.MoreCommands.Select(c => c.As<ICommandContextItem>()).ToArray();
        Check(more.Any(x => x.Title.Contains("设置")), "More menu exposes settings");
        var full = more.Single(x => x.Title.Contains("查看全文"));
        var page = full.Command.As<IContentPage>();
        var form = page.GetContent().Select(x => x.As<IFormContent>()).Single();
        using var json = JsonDocument.Parse(form.TemplateJson);
        using var bindings = JsonDocument.Parse(form.DataJson);
        string? BoundValue(JsonElement element)
        {
            var expression = element.GetString();
            if (expression is null || !expression.StartsWith("${", StringComparison.Ordinal) || !expression.EndsWith('}'))
                throw new InvalidOperationException("Expected protected data binding for user text.");
            return bindings.RootElement.GetProperty(expression[2..^1]).GetString();
        }
        var card = json.RootElement;
        var source = card.GetProperty("body").EnumerateArray().Single(x => x.TryGetProperty("id", out var id) && id.GetString() == "source");
        Check(BoundValue(source.GetProperty("value")) == expectedSource, "Opened full page contains the source for the current query");
        var hasResult = card.GetProperty("body").EnumerateArray().Any(x => x.TryGetProperty("inlines", out var a)
            && a.EnumerateArray().Any(y => y.TryGetProperty("text", out var t) && BoundValue(t) == "等待输入"));
        Check(hasResult, "Opened full page contains the completed cached translation");
        Check(card.GetProperty("actions").EnumerateArray().Any(x=>x.GetProperty("id").GetString() == "copy"), "Copy action is available (never invoked by this test)");
    }

    private static string[] ActionIds(JsonElement card) =>
        card.TryGetProperty("actions", out var array)
        ? array.EnumerateArray().Select(x => x.GetProperty("id").GetString() ?? "").ToArray() : [];

    private static string InspectSettings(IContentPage page)
    {
        // Read only. In particular, normal discovery never navigates away from an unsaved editor.
        var forms = page.GetContent().Select(c => c.As<IFormContent>()).ToArray();
        Check(forms.Length >= 2, "Settings are embedded Adaptive Cards with navigation and an editable panel");
        using var nav = JsonDocument.Parse(forms[0].TemplateJson);
        string[] expected = ["home", "baidu", "ai", "test"];
        Check(expected.All(ActionIds(nav.RootElement).Contains), "Home, Baidu, AI and engine tests are available in the embedded settings");
        foreach (var form in forms)
        {
            using var doc = JsonDocument.Parse(form.TemplateJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("actions", out var actions)) continue;
            Check(!actions.EnumerateArray().Any(a =>
                a.GetProperty("type").GetString() == "Action.OpenUrl" ||
                (a.TryGetProperty("id", out var id) && id.GetString() == "open") ||
                (a.TryGetProperty("title", out var label) && label.GetString()?.Contains("打开") == true)),
                "This settings card never redirects to a separate settings window");
        }
        using var editorJson = JsonDocument.Parse(forms[^1].TemplateJson);
        var editor = editorJson.RootElement;
        var inputs = editor.GetProperty("body").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString()!.StartsWith("Input.", StringComparison.Ordinal)).ToArray();
        var ids = inputs.Select(x => x.GetProperty("id").GetString()).ToArray();
        var buttons = ActionIds(editor);
        foreach (var field in inputs.Where(i => i.GetProperty("id").GetString()!.StartsWith("newKey", StringComparison.Ordinal)))
            Check(field.GetProperty("style").GetString() == "password" && !field.TryGetProperty("value", out _),
                  "Secret editor uses a masked PasswordBox with no stored value bound into the card");
        string current;
        if (ids.Contains("order") && ids.Contains("mode") && ids.Contains("shortcut")) current = "home";
        else if (ids.Contains("account") && ids.Contains("advanced") && ids.Contains("enabled")) current = "baidu";
        else if (ids.Contains("endpoint") && ids.Contains("model") && ids.Contains("prompt") && ids.Contains("enabled")) current = "ai";
        else if (buttons.Contains("test-baidu") && buttons.Contains("test-ai") && buttons.Contains("test-all")) current = "test";
        else throw new InvalidOperationException("The current embedded editor has no recognized configuration fields or probe controls.");
        Check(current == "test" || buttons.Contains("save"), "Current settings section supplies real configuration or explicit probe controls");
        return current;
    }

    private static void InspectSimulationSections(IContentPage settings)
    {
        var initial = InspectSettings(settings);
        var nav = settings.GetContent()[0].As<IFormContent>();
        void Navigate(string section) =>
            nav.SubmitForm("{}", JsonSerializer.Serialize(new { action = section }));
        try
        {
            // Only fixed navigation IDs reach this callback. Never invoke save/reset/remove/probe.
            foreach (var section in new[] { "home", "baidu", "ai", "test" })
            {
                Navigate(section);
                Check(InspectSettings(settings) == section, "Read embedded settings section: " + section);
            }
        }
        finally { Navigate(initial); }
    }
}
