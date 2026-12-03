using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Translate.Core;
using Translate.Extension.EdgeLocal;

int count = 0;
void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); Console.WriteLine($"PASS {++count}: {name}"); }
using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
async Task<HttpResponseMessage> Post(LoopbackPage page, string path, object data, bool origin = true)
{
    using var req = new HttpRequestMessage(HttpMethod.Post, page.Address + path);
    if (origin) req.Headers.Add("Origin", new Uri(page.Address).GetLeftPart(UriPartial.Authority));
    req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(data));
    req.Content.Headers.ContentType = new("application/json");
    return await http.SendAsync(req);
}
var ready = new { ez = "available", ze = "available" };
var need = new { ez = "downloadable", ze = "downloadable" };
const string source = "Hello, 世界!\n${x} end";
using (var check = new LoopbackPage("check", "ez", null))
{
    var document = await http.GetAsync(check.Address);
    var html = await document.Content.ReadAsStringAsync();
    Check(document.IsSuccessStatusCode && document.Headers.CacheControl!.NoStore && !html.Contains(source), "trusted page contains no input; HTTP cache disabled");
    Check((await Post(check, "input", ready)).StatusCode == HttpStatusCode.Forbidden, "capability check cannot release source");
    Check((await Post(check, "result", new { ez="downloadable", ze="available", code="checked", text="" })).IsSuccessStatusCode && !(await check.Answer).State.NeedsPreparation, "two directions retain distinct readiness");
}
using (var page = new LoopbackPage("translate", "ez", source))
{
    Check((await Post(page, "input", ready, false)).StatusCode == HttpStatusCode.Forbidden, "input requires exact local origin");
    Check((await Post(page, "input", need)).StatusCode == HttpStatusCode.Forbidden, "missing model never receives source");
    var released = await Post(page, "input", ready);
    Check((await released.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("text").GetString() == source, "ready direction receives complete input");
    Check((await Post(page, "input", ready)).StatusCode == HttpStatusCode.Forbidden, "input is available to this job only once");
    Check((await Post(page, "result", new { ez="available",ze="available",code="translated",text="译文\n末段" })).IsSuccessStatusCode && (await page.Answer).Text == "译文\n末段", "successful local result preserves full text");
}

// Isolated directory created by this process. Only its one known port record is removed.
var scratch = Directory.CreateTempSubdirectory("Translate-EdgeOriginTests-");
try
{
    Uri first, second;
    using (var page = ProfileOrigin.Open(scratch.FullName, "check", "ez", null))
    {
        first = new(page.Address);
        await page.VerifyOwnershipAsync(CancellationToken.None);
    }
    using (var page = ProfileOrigin.Open(scratch.FullName, "prepare", "ez", null)) second = new(page.Address);
    using (var page = ProfileOrigin.Open(scratch.FullName, "translate", "ze", source))
    {
        var third = new Uri(page.Address);
        Check(first.Authority == second.Authority && second.Authority == third.Authority, "check, preparation and translation keep the same origin after listener restart");
        Check(first.AbsolutePath != second.AbsolutePath && second.AbsolutePath != third.AbsolutePath, "each job keeps a fresh high-entropy capability");
    }
    using (var other = ProfileOrigin.Open(scratch.FullName, "check", "ez", null))
    {
        bool refused = false;
        try { using var collision = ProfileOrigin.Open(scratch.FullName, "check", "ez", null); }
        catch (LocalTranslationException) { refused = true; }
        Check(refused && File.ReadAllText(Path.Combine(scratch.FullName, "origin-port")) == first.Port.ToString(), "occupied saved port is refused and is never silently replaced");
    }
}
finally
{
    // Ignore cleanup failures. A failed test cannot delete any other files or recurse.
    try
    {
        if ((scratch.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            File.Delete(Path.Combine(scratch.FullName, "origin-port"));
            if (!scratch.EnumerateFileSystemInfos().Any()) scratch.Delete(recursive: false);
        }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
}
if (args.Length == 0) return;
if (args.Length != 2 || args[0] is not ("--check" or "--probe" or "--prepare" or "--live"))
    throw new ArgumentException("Use --check|--probe|--prepare|--live <dedicated-profile-directory>. --check only asks for availability; --prepare opens an interactive local page.");
string profile = Path.GetFullPath(args[1]);
var edge = new EdgeTranslator(profile);
using var cancel = new CancellationTokenSource(args[0] == "--prepare" ? TimeSpan.FromMinutes(16) : TimeSpan.FromMinutes(1));
Console.WriteLine("Edge status: " + await edge.CheckAsync(cancel.Token));
if (args[0] == "--check") return;
if (args[0] == "--prepare") { Console.WriteLine(await edge.PrepareAsync(cancel.Token)); return; }
if (args[0] == "--probe")
{
    try { var chinese = await edge.TranslateAsync("Good morning.", TargetLanguage.SimplifiedChinese, cancel.Token); Check(chinese.Length > 0, "real installed model produced text"); }
    catch (LocalTranslationException e) { Console.WriteLine("Real translation was not completed: " + e.Message); }
    return;
}
foreach (var (text,target) in new[] { ("Good morning.", TargetLanguage.SimplifiedChinese), ("明天见。", TargetLanguage.English) })
{
    string reply = await edge.TranslateAsync(text, target, cancel.Token);
    Check(!string.IsNullOrWhiteSpace(reply) && reply != text, "live translation " + target);
    Console.WriteLine(reply);
}
