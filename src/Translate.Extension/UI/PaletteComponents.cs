using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace Translate.Extension;

internal sealed partial class UiAction : InvokableCommand
{
    private readonly Func<ICommandResult> _run;
    public UiAction(string name, Func<ICommandResult> run) { Name = name; _run = run; }
    public override ICommandResult Invoke() => _run();
}

internal sealed partial class UiCard : FormContent
{
    private readonly Func<string, JsonObject, ICommandResult> _submit;
    internal UiCard(object[] body, object[] actions, Func<string, JsonObject, ICommandResult> submit, string version = "1.3")
    {
        _submit = submit;
        // The host always expands TemplateJson as an Adaptive Card template. Bind user
        // text as data so literal expressions such as "${temperature}" survive rendering.
        var template = JsonSerializer.SerializeToNode(new { type = "AdaptiveCard", version, body, actions })!;
        var data = new JsonObject();
        BindText(template, data);
        DataJson = data.ToJsonString();
        TemplateJson = template.ToJsonString();
    }

    private static void BindText(JsonNode node, JsonObject data)
    {
        if (node is JsonObject obj)
        {
            foreach (var (key, val) in obj.ToArray())
            {
                if (key is "text" or "value" or "title" && val is JsonValue v && v.TryGetValue<string>(out var str))
                {
                    var id = $"field{data.Count}";
                    data[id] = str;
                    obj[key] = "${" + id + "}";
                }
                else if (val is not null) BindText(val, data);
            }
        }
        else if (node is JsonArray arr)
            foreach (var child in arr) if (child is not null) BindText(child, data);
    }
    internal static object Label(string text, bool bold = false) => new { type = "TextBlock", text, wrap = true, weight = bold ? "Bolder" : "Default" };
    // TextRun doesn't interpret a user's formulas, URLs or markdown as UI markup.
    internal static object Plain(string value) => new { type = "RichTextBlock", inlines = new[] { new { type = "TextRun", text = value } } };
    internal static object Button(string id, string title) => new { type = "Action.Submit", id, title, data = new { action = id } };
    internal static string? Field(JsonObject obj, string key)
        => obj[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
    private static JsonObject Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }
    private ICommandResult Dispatch(string? action, string inputs, string data)
    {
        var fields = Parse(inputs);
        string? id = Field(Parse(data), "action") ?? Field(fields, "action");
        if (string.IsNullOrEmpty(id)) id = action;
        return _submit(id ?? "", fields);
    }
    public override ICommandResult SubmitForm(string inputs, string data) => Dispatch(null, inputs, data);
    public override ICommandResult SubmitForm(string inputs) => Dispatch(null, inputs, "");
}

internal sealed partial class ExtensionSettingsLink : ICommandSettings
{
    public IContentPage SettingsPage { get; }
    public ExtensionSettingsLink(IContentPage page) => SettingsPage = page;
}
