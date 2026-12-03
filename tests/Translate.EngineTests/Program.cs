using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Translate.Core;

var defaults = new TranslationSettings { BaiduAppId = "test-app", BaiduAdvanced = true };
var cases = new List<(string Name, Func<Task> Run)>();
void Add(string name, Func<Task> test) => cases.Add((name, test));
void Check(bool value, string description = "assertion failed") { if (!value) throw new Exception(description); }
TranslationService Create(Func<TranslationSettings> settings, Script handler, Func<EngineId,string,string?>? key = null, int timeoutMs = 3000, ILocalTranslator? local = null) =>
    new(settings, key ?? ((_, _) => "stub-secret"), handler, TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(timeoutMs), local);
HttpResponseMessage Json(object value, int status = 200) =>
    new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
HttpResponseMessage Ai(string text, string finish = "stop") => Json(new { choices = new[] { new { message = new { content = text }, finish_reason = finish } } });
HttpResponseMessage Baidu(string input, string output) => Json(new { to = "zh", trans_result = new[] {new {src=input, dst=output}} });
async Task<string> Fails(Func<Task<TranslationResult>> action) {
    try { await action(); throw new Exception("expected TranslationException"); } catch (TranslationException e) { return e.Message; }
}
Dictionary<string,string> Unpack(string encoded) => encoded.Split('&').Select(s => s.Split('=', 2)).ToDictionary(
    p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
Add("Baidu signature, direction, Unicode and source confidentiality", async () => {
    string text = "这段 A+B & = 100% 😀";
    var script = new Script(async (req, ct) => {
        var values = Unpack(await req.Content!.ReadAsStringAsync(ct));
        Check(req.RequestUri!.AbsoluteUri == "https://fanyi-api.baidu.com/api/trans/vip/translate" && req.Method == HttpMethod.Post);
        Check(values["q"] == text && values["from"] == "zh" && values["to"] == "en");
        Check(!values.ContainsValue("stub-secret"));
        var signature = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("test-app" + text + values["salt"] + "stub-secret"))).ToLowerInvariant();
        Check(signature == values["sign"]);
        return Json(new {to="en", trans_result=new[]{new { src=text, dst="translation" }}});
    });
    using var service = Create(() => defaults, script);
    var result = await service.TranslateAsync(text, TargetLanguage.English);
    Check(result.Text == "translation" && result.Engine == EngineId.Baidu && script.Calls == 1);
});
Add("Baidu multiline, formulas, omitted rows and fallback", async () => {
    string text = "one\r\n\r\n$E=mc^2$\r\nlast";
    int phase = 0;
    var script = new Script((req, ct) => Task.FromResult(req.RequestUri!.Host.Contains("baidu") ?
        (phase++ == 0 ? Json(new {to="zh",trans_result=new[]{new {src="one",dst="一"},new {src="$E=mc^2$",dst="$E=mc^2$"},new{src="last",dst="尾"}}})
        : Json(new {to="zh",trans_result=new[]{new {src="one",dst="一"}}})) : Ai("一\n\n$E=mc^2$\n末段")));
    using var service = Create(() => defaults, script);
    Check((await service.TranslateAsync(text, TargetLanguage.SimplifiedChinese)).Text == "一\r\n\r\n$E=mc^2$\r\n尾");
    Check((await service.TranslateAsync(text, TargetLanguage.SimplifiedChinese)).Engine == EngineId.Ai && script.Calls == 3);
});
Add("AI preset, editable prompt, model and separated content", async () => {
    var cfg = defaults with {AiFirst=true, AiPrompt="定制风格"};
    string question = "What does “复习” mean?";
    var script = new Script(async (req,ct) => {
        Check(req.RequestUri!.AbsoluteUri == "https://api.deepseek.com/chat/completions");
        Check(req.Headers.Authorization?.ToString() == "Bearer stub-secret");
        using var j = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
        var body = j.RootElement;
        Check(body.GetProperty("thinking").GetProperty("type").GetString()=="disabled" && body.GetProperty("model").GetString()=="deepseek-flash");
        var messages = body.GetProperty("messages");
        var sys = messages[0].GetProperty("content").GetString()!;
        Check(messages[0].GetProperty("role").GetString()=="system" && sys.Contains(cfg.AiPrompt) && sys.Contains("简体中文"));
        Check(messages[1].GetProperty("content").GetString()==question && messages[1].GetProperty("role").GetString()=="user");
        return Ai("“复习”是什么意思？");
    });
    using var service = Create(() => cfg,script);
    var result=await service.TranslateAsync(question,TargetLanguage.SimplifiedChinese);
    Check(result.Engine==EngineId.Ai && result.Source.Contains("deepseek-flash") && script.Calls==1);
});
Add("Custom base URLs, scope, redirect rejection and secret rotation", async () => {
    Check(TranslationService.GetAiOrigin("http://example.org")==null);
    Check(TranslationService.GetAiOrigin("https://a:b@example.org/v1")==null);
    Check(TranslationService.GetAiOrigin("https://example.org/v1?key=a")==null);
    Check(TranslationService.GetAiOrigin("https://EXAMPLE.org:443/v1")=="https://example.org");
    var cfg=defaults with {AiBaseUrl="https://one.example:444/v1",AiFirst=true};
    var script=new Script(async(req,ct)=>{
        Check(req.RequestUri!.AbsoluteUri=="https://one.example:444/v1/chat/completions");
        using var j=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
        Check(!j.RootElement.TryGetProperty("thinking",out _));
        var response=new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        response.Headers.Location=new Uri("https://unrelated.example/chat/completions"); return response;
    });
    using var service=Create(()=>cfg,script,(engine,scope)=>scope=="https://one.example:444"?"first-key":null);
    Check((await Fails(()=>service.TestAsync(EngineId.Ai))).Contains("重定向") && script.Calls==1);
    cfg=cfg with {AiBaseUrl="https://two.example/v1/chat/completions"};
    Check(service.ConfigurationIssue(EngineId.Ai)!=null);
    await Fails(()=>service.TestAsync(EngineId.Ai)); Check(script.Calls==1);
});
Add("Input boundaries use Unicode scalar and UTF-8 byte counts", async () => {
    var cfg=defaults with {BaiduAdvanced=false};
    var script=new Script((req,ct)=>Task.FromResult(Ai("保留全文")));
    using var service=Create(()=>cfg,script);
    var standard=await Fails(()=>service.OnlyAsync(EngineId.Baidu,new string('a',1001),TargetLanguage.SimplifiedChinese));
    Check(standard.Contains("1000") && script.Calls==0);
    cfg=cfg with {BaiduAdvanced=true};
    var bytes=await Fails(()=>service.OnlyAsync(EngineId.Baidu,new string('汉',2001),TargetLanguage.English));
    Check(bytes.Contains("UTF-8") && script.Calls==0);
    var result=await service.TranslateAsync(new string('汉',2001),TargetLanguage.English);
    Check(result.Engine==EngineId.Ai && script.Calls==1);
    await Fails(()=>service.TranslateAsync(new string('e',32001),TargetLanguage.SimplifiedChinese)); Check(script.Calls==1);
    ProviderProtocol.CheckLength(EngineId.Baidu,string.Concat(Enumerable.Repeat("😀",1000)),cfg.GetProfiles()[0] with {BaiduAdvanced=false});
});
Add("Single and all failures keep error text safe", async () => {
    var script=new Script((req,ct)=>Task.FromResult(req.RequestUri!.Host.Contains("baidu") ?
        Json(new {error_code="52003",error_msg="secret/user input"}) : Ai("bad partial","length")));
    using var service=Create(()=>defaults,script);
    var message=await Fails(()=>service.TranslateAsync("private source",TargetLanguage.SimplifiedChinese));
    Check(script.Calls==2 && message.Contains("百度") && message.Contains("AI") && message.Contains("截断"));
    Check(!message.Contains("secret") && !message.Contains("private") && !message.Contains("partial"));
    await Fails(()=>service.OnlyAsync(EngineId.Ai,"private source",TargetLanguage.SimplifiedChinese));Check(script.Calls==3);
});
Add("Unknown, empty or interrupted AI results never succeed", async () => {
    object[] payloads = [new {choices = System.Array.Empty<object>()}, new { choices=new[]{new {message=new {content="  "},finish_reason="stop"}} },
        new {choices=new[]{new {message=new {reasoning_content="wrong"},finish_reason="stop"}}}, new {choices=new[]{42}}];
    int n=0;
    var script=new Script((req,ct)=>Task.FromResult(Json(payloads[n++])));
    using var service=Create(()=>defaults,script);
    foreach(var _ in payloads) await Fails(()=>service.TestAsync(EngineId.Ai));
    Check(script.Calls==payloads.Length);
});
Add("Probe uses fixed text, no fallback and shared cooldown", async () => {
    var script=new Script(async(req,ct)=>{
        using var j=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
        Check(j.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()==TranslationService.TestSentence);
        var resp=new HttpResponseMessage((HttpStatusCode)429);
        resp.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromSeconds(8));return resp;
    });
    using var service=Create(()=>defaults,script);
    Check((await Fails(()=>service.TestAsync(EngineId.Ai))).Contains("受限"));
    Check((await Fails(()=>service.OnlyAsync(EngineId.Ai,"other",TargetLanguage.English))).Contains("限流") && script.Calls==1);
});
Add("Repeated invalid key is skipped until manual recheck", async () => {
    int n=0; var script=new Script((req,ct)=>Task.FromResult(n++==0?new HttpResponseMessage(HttpStatusCode.Unauthorized):Ai("译文")));
    using var service=Create(()=>defaults,script);
    await Fails(()=>service.OnlyAsync(EngineId.Ai,"input",TargetLanguage.SimplifiedChinese));
    await Fails(()=>service.OnlyAsync(EngineId.Ai,"other",TargetLanguage.SimplifiedChinese));
    Check(script.Calls==1);
    Check((await service.TestAsync(EngineId.Ai)).Text=="译文");
    Check((await service.OnlyAsync(EngineId.Ai,"again",TargetLanguage.SimplifiedChinese)).Text=="译文" && script.Calls==3);
});
Add("User cancellation stops fallback; timeout allows fallback", async () => {
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var script=new Script(async(req,ct)=>{
        if(req.RequestUri!.Host.Contains("baidu")) { started.TrySetResult(); await Task.Delay(Timeout.Infinite,ct); }
        return Ai("备用结果");
    });
    using var service=Create(()=>defaults,script,timeoutMs:200);
    using var cts=new CancellationTokenSource();
    var pending=service.TranslateAsync("hello",TargetLanguage.SimplifiedChinese,cts.Token);
    await started.Task; cts.Cancel();
    try{await pending; throw new Exception("expected cancellation");}catch(OperationCanceledException){}
    Check(script.Calls==1);
    Check((await service.TranslateAsync("again",TargetLanguage.SimplifiedChinese)).Engine==EngineId.Ai && script.Calls==3);
});
Add("Standard plan shares its 1 QPS gate across preview, manual and test", async () => {
    var cfg=defaults with {BaiduAdvanced=false};
    var sends=new List<long>();
    var script=new Script(async(req,ct)=>{
        var source=Unpack(await req.Content!.ReadAsStringAsync(ct))["q"];
        lock(sends) sends.Add(Stopwatch.GetTimestamp());
        return Baidu(source,"译文");
    });
    using var service=Create(()=>cfg,script);
    var first=service.TranslateAsync("hello",TargetLanguage.SimplifiedChinese);
    var test=service.TestAsync(EngineId.Baidu);
    using var cts=new CancellationTokenSource();
    var cancelled=service.OnlyAsync(EngineId.Baidu,"late",TargetLanguage.SimplifiedChinese,cts.Token);
    cts.Cancel(); try {await cancelled; throw new Exception("expected cancellation");}catch(OperationCanceledException){}
    var done=await Task.WhenAll(first,test);
    Check(sends.Count==2 && Stopwatch.GetElapsedTime(sends[0],sends[1])>TimeSpan.FromMilliseconds(940));
    Check(done[1].Elapsed < TimeSpan.FromMilliseconds(500), "probe elapsed must exclude the local gate wait");
});
Add("Disabled and missing settings generate no network requests",async()=>{
    var cfg=defaults with {BaiduEnabled=false,AiEnabled=false};
    var script=new Script((req,ct)=>throw new Exception("unexpected HTTP"));
    using var service=Create(()=>cfg,script,(engine,scope)=>null);
    await Fails(()=>service.TranslateAsync("literal",TargetLanguage.English));
    cfg=cfg with {AiEnabled=true}; Check(service.ConfigurationIssue(EngineId.Ai)!=null);
    await Fails(()=>service.TranslateAsync("literal",TargetLanguage.English)); Check(script.Calls==0);
});
Add("Missing paragraphs or formulas never become successful translations", async () => {
    var script=new Script((req,ct)=>Task.FromResult(Ai("首段。\n\n尾段。")));
    using var service=Create(()=>defaults,script);
    Check((await Fails(()=>service.OnlyAsync(EngineId.Ai,"Hello.\n\nThe equation is $E=mc^2$.",TargetLanguage.SimplifiedChinese))).Contains("公式"));
    Check((await Fails(()=>service.OnlyAsync(EngineId.Ai,"First.\n\nSecond.\n\nThird.",TargetLanguage.SimplifiedChinese))).Contains("段落"));
});
Add("Probe uses the displayed settings snapshot when the saved destination changes", async () => {
    var visible=defaults with {AiBaseUrl="https://old.example/v1",AiModel="visible"};
    var saved=defaults with {AiBaseUrl="https://new.example/v1",AiModel="other"};
    var script=new Script((req,ct)=>{
        Check(req.RequestUri!.Host=="old.example" && req.Headers.Authorization?.Parameter=="old-key");
        return Task.FromResult(Ai("固定样句"));
    });
    using var service=Create(()=>saved,script,(_,origin)=>origin=="https://old.example"?"old-key":"wrong-key");
    var result=await service.TestSnapshotAsync(EngineId.Ai,visible);
    Check(result.Source.Contains("visible") && script.Calls==1);
    var retry=await service.OnlySnapshotAsync(EngineProfile.LegacyAiId,visible,"private sentence",TargetLanguage.English);
    Check(retry.Source.Contains("visible") && script.Calls==2);
});
Add("V1 JSON migration retains order, preferences, original credential slot and disabled state", async () => {
    var legacy=JsonSerializer.Deserialize<TranslationSettings>("""{"BaiduEnabled":false,"BaiduAppId":"old-bd","AiFirst":true,"AiEnabled":true,"AiBaseUrl":"https://legacy.example/v1","AiModel":"v1-model","AiPrompt":"old-prompt"}""")!;
    var profiles=legacy.GetProfiles();
    Check(profiles.Select(x=>x.Id).SequenceEqual(["ai","baidu","edge-local"]));
    Check(profiles[1].BaiduAppId=="old-bd" && !profiles[1].Enabled && profiles[0].AiPrompt=="old-prompt" && profiles[2].Enabled);
    Check(TranslationService.CredentialBinding(profiles[0])=="https://legacy.example" && TranslationService.CredentialBinding(profiles[2]) is null);
    var cfg=legacy with {Profiles=[profiles[1],profiles[0],profiles[2]]};
    var reloaded=JsonSerializer.Deserialize<TranslationSettings>(JsonSerializer.Serialize(cfg))!;
    Check(reloaded.GetProfiles().SequenceEqual(cfg.GetProfiles()));
    var script=new Script((req,_)=>{Check(req.Headers.Authorization?.Parameter=="old-key");return Task.FromResult(Ai("旧版可继续用"));});
    using var service=Create(()=>reloaded,script,(engine,scope)=>engine==EngineId.Ai&&scope=="https://legacy.example"?"old-key":null);
    var result=await service.TranslateAsync("hello",TargetLanguage.SimplifiedChinese);
    Check(result.InstanceId==EngineProfile.LegacyAiId && script.Calls==1);
});
Add("Different AI instances at one origin retain their own models, prompts, credentials and names", async () => {
    var first=EngineProfile.NewAi() with {Name="A",AiBaseUrl="https://one.example/v1",AiModel="a",AiPrompt="study"};
    var second=EngineProfile.NewAi() with {Name="B",AiBaseUrl="https://one.example/v2",AiModel="b",AiPrompt="work"};
    var cfg=new TranslationSettings { Profiles=[first,first with {Name="duplicate"},second] };
    var k1=TranslationService.CredentialBinding(first)!; var k2=TranslationService.CredentialBinding(second)!;
    Check(k1!=k2 && k1!="https://one.example" && k2!="https://one.example" && cfg.GetProfiles().Length==2);
    var order=new List<string>(); var script=new Script(async(req,ct)=>{
        using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));var root=body.RootElement;
        string model=root.GetProperty("model").GetString()!;order.Add(model);
        var profile=model=="a"?first:second;
        Check(root.GetProperty("messages")[0].GetProperty("content").GetString()!.Contains(profile.AiPrompt));
        Check(req.Headers.Authorization?.Parameter==(model=="a"?"key-a":"key-b"));
        return model=="a"?new HttpResponseMessage(HttpStatusCode.BadGateway):Ai("第二译文");
    });
    using var service=Create(()=>cfg,script,(_,scope)=>scope==k1?"key-a":scope==k2?"key-b":null);
    var r=await service.TranslateAsync("ask",TargetLanguage.SimplifiedChinese);
    Check(r.InstanceId==second.Id && r.Source.Contains("B") && r.Source.Contains("one.example") && order.SequenceEqual(["a","b"]));
    Check((await service.OnlyAsync(second.Id,"another",TargetLanguage.SimplifiedChinese)).InstanceId==second.Id);
    await Fails(()=>service.OnlyAsync("removed-id","never send",TargetLanguage.English));
    await Fails(()=>service.OnlyAsync(null!,"never send",TargetLanguage.English));
    Check(order.SequenceEqual(["a","b","b"]));
    cfg=cfg with {Profiles=[second,first]};
    Check((await service.TranslateAsync("reordered",TargetLanguage.SimplifiedChinese)).InstanceId==second.Id && order.SequenceEqual(["a","b","b","b"]));
});
Add("Changing an AI endpoint never reuses the previous secret or the reserved default AI key", async () => {
    var profile=EngineProfile.NewAi() with {AiBaseUrl="https://one.example/v1"};
    var cfg=new TranslationSettings{Profiles=[profile]};
    string old=TranslationService.CredentialBinding(profile)!;
    var script=new Script((_,_)=>Task.FromResult(Ai("完成")));
    using var service=Create(()=>cfg,script,(_,scope)=>scope==old || scope=="https://two.example" ? "saved" : null);
    Check((await service.TestAsync(profile.Id)).InstanceId==profile.Id);
    cfg=cfg with {Profiles=[profile with {AiBaseUrl="https://two.example/v1"}]};
    Check(service.ConfigurationIssue(profile.Id)!=null);
    await Fails(()=>service.TestAsync(profile.Id)); Check(script.Calls==1);
});
Add("Rate limits follow actual credentials, including duplicate-key profiles, and skip to a distinct key", async () => {
    var a=EngineProfile.NewAi();var b=EngineProfile.NewAi();var c=EngineProfile.NewAi();
    var cfg=new TranslationSettings{Profiles=[a,b,c]};
    string independent=TranslationService.CredentialBinding(c)!;
    var sent=new List<string>();var script=new Script((req,_)=>{
        var key=req.Headers.Authorization!.Parameter!;sent.Add(key);
        if(key=="alone") return Task.FromResult(Ai("完成"));
        var r=new HttpResponseMessage((HttpStatusCode)429);r.Headers.RetryAfter=new RetryConditionHeaderValue(TimeSpan.FromSeconds(6));return Task.FromResult(r);
    });
    using var service=Create(()=>cfg,script,(_,scope)=>scope==independent?"alone":"shared");
    var r=await service.TranslateAsync("one",TargetLanguage.SimplifiedChinese);
    Check(r.InstanceId==c.Id && sent.SequenceEqual(["shared","alone"]));
    await Fails(()=>service.TestAsync(b.Id)); Check(sent.Count==2);
});
Add("Edge-only offline translation and probes neither read credentials nor call HTTP", async () => {
    var edge=new TranslationSettings().GetProfiles().Last();
    var cfg=new TranslationSettings{Profiles=[edge]};
    var local=new StubLocal((text,target,ct)=>Task.FromResult(text==TranslationService.TestSentence?"固定样句":"离线结果"));
    var script=new Script((_,_)=>throw new Exception("unexpected outgoing HTTP"));
    int secrets=0; using var service=Create(()=>cfg,script,(_,_)=>{secrets++;return null;},local:local);
    Check(service.ConfigurationIssue(edge.Id)==null && TranslationService.CredentialBinding(edge)==null);
    var r=await service.TranslateAsync("offline",TargetLanguage.SimplifiedChinese);
    Check(r.Text=="离线结果" && r.Engine==EngineId.EdgeLocal && r.InstanceId==edge.Id);
    Check((await service.TestSnapshotAsync(edge.Id,cfg)).Text=="固定样句" && local.Calls==2 && script.Calls==0 && secrets==0);
    local.AvailabilityIssue="本机尚未准备模型。";
    Check((await Fails(()=>service.OnlyAsync(edge.Id,"skip",TargetLanguage.English))).Contains("准备模型") && local.Calls==2 && script.Calls==0);
});
Add("Offline fallback uses both directions; cancellation in first cloud attempt never activates local", async () => {
    var a=EngineProfile.NewAi();var edge=defaults.GetProfiles().Last();
    var cfg=new TranslationSettings{Profiles=[a,edge]};
    var seen=new List<TargetLanguage>();var local=new StubLocal((text,target,ct)=>{seen.Add(target);return Task.FromResult("离线保底");});
    var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    bool block=false;var script=new Script(async(_,ct)=>{if(block){started.TrySetResult();await Task.Delay(Timeout.Infinite,ct);}return Ai("","length");});
    using var service=Create(()=>cfg,script,local:local);
    foreach(var dir in new[]{TargetLanguage.English,TargetLanguage.SimplifiedChinese}) Check((await service.TranslateAsync("sample",dir)).InstanceId==edge.Id);
    Check(seen.SequenceEqual([TargetLanguage.English,TargetLanguage.SimplifiedChinese]));
    block=true;using var cts=new CancellationTokenSource();var pending=service.TranslateAsync("later",TargetLanguage.English,cts.Token);
    await started.Task;cts.Cancel();try{await pending;throw new Exception("expected cancellation");}catch(OperationCanceledException){}
    Check(seen.Count==2 && script.Calls==3);
});
Add("Local timeout falls back, explicit local cancellation does not submit to another service", async () => {
    var edge=defaults.GetProfiles().Last();var a=EngineProfile.NewAi();
    var cfg=new TranslationSettings{Profiles=[edge,a]};
    var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var local=new StubLocal(async(_,_,ct)=>{started.TrySetResult();await Task.Delay(Timeout.Infinite,ct);return "late";});
    var script=new Script((_,_)=>Task.FromResult(Ai("下一家")));
    using var service=Create(()=>cfg,script,timeoutMs:180,local:local);
    using var cts=new CancellationTokenSource();var pending=service.TranslateAsync("one",TargetLanguage.English,cts.Token);
    await started.Task;cts.Cancel();try{await pending;throw new Exception("expected cancellation");}catch(OperationCanceledException){}
    Check(script.Calls==0);
    Check((await service.TranslateAsync("two",TargetLanguage.English)).InstanceId==a.Id && script.Calls==1);
    cfg=cfg with {Profiles=[]};await Fails(()=>service.TranslateAsync("never",TargetLanguage.English));
    Check(script.Calls==1);
});
Add("Offline failures expose safe messages only; same-name profiles keep distinct identity", async () => {
    var edge=defaults.GetProfiles().Last();var a=EngineProfile.NewAi() with {Name=edge.Name};
    var cfg=new TranslationSettings{Profiles=[edge,a]};
    var local=new StubLocal((_,_,_)=>throw new IOException("unfiltered private input"));
    var script=new Script((_,_)=>Task.FromResult(Ai("ok")));
    using var service=Create(()=>cfg,script,local:local);
    var msg=await Fails(()=>service.TestAsync(edge.Id));
    Check(!msg.Contains("private")&&script.Calls==0);
    var result=await service.TranslateAsync("next",TargetLanguage.English);Check(result.InstanceId==a.Id && local.Calls==2 && script.Calls==1);
});
int failed=0;
foreach (var (name, test) in cases) {
    try { await test(); Console.WriteLine("PASS " + name); }
    catch(Exception e) { failed++;Console.Error.WriteLine("FAIL " + name + "\n" + e); }
}
Console.WriteLine($"{cases.Count-failed}/{cases.Count} engine tests passed (stubbed HTTP, no external traffic).");
return failed==0 ? 0 : 1;

sealed class Script(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> step) : HttpMessageHandler
{
    private int _calls;
    public int Calls=>Volatile.Read(ref _calls);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) {
        Interlocked.Increment(ref _calls);return step(request,ct);
    }
}

sealed class StubLocal(Func<string,TargetLanguage,CancellationToken,Task<string>> translate) : ILocalTranslator
{
    public string? AvailabilityIssue { get; set; }
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Task<string> TranslateAsync(string text, TargetLanguage target, CancellationToken ct)
    { Interlocked.Increment(ref _calls); return translate(text,target,ct); }
}
