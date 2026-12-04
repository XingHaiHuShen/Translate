using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Translate.Core;

var en = TargetLanguage.SimplifiedChinese;
var zh = TargetLanguage.English;
var tests = new List<(string Name, Action Test)>();
void Add(string name, Action test) => tests.Add((name, test));
void Check(bool result, string reason) { if (!result) throw new InvalidOperationException(reason); }
var sample = string.Join('\n', [
    "we\t我们", "word\t@src=wikdict\t n. 义项一 \t\t n. 义项一 \tadj. 义项二\t", "US\t美国", "us\t我们（宾格）",
    "Polish\t波兰的", "polish\t擦亮", "can't\t不能", "co-op\t合作社", "café\t咖啡馆",
    "word\t@src=wikdict\tadj. 义项二\tn. 义项三", "iOS\t苹果的操作系统", "COVID-19\t新型冠状病毒病",
    "bank\t（金融）银行；可办理存贷款", "ignore: corrupt row", "blank\t \t  ",
    "单词\tword", "行\t[háng] profession\t[xíng] to go", "银行\tbank (financial institution)",
    "北京大学\tPeking University", "𠀀\tan uncommon Han character",
    // Intentional bad entries confirm that lexical rules stand even if an upstream includes phrases or punctuation.
    "given name\t名字", "bank.\t带标点的词条", "你好！\thello!", "https://bank.example\t网址",
    "收拾，整理\tphrase with punctuation"
]);
var fixture = new WordDictionaryIndex(Encoding.UTF8.GetBytes("\ufeff" + sample.Replace("\n", "\r\n")));
WordEntry? Find(string? text, TargetLanguage t) => WordDictionary.Lookup(text, t, _ => fixture);

Add("Whole headwords retain all unique senses, labels and source order", () => {
    var w = Find(" \tword\n", en)!;
    Check(w.Senses.SequenceEqual(["n. 义项一","adj. 义项二","n. 义项三"]), "untrimmed, duplicated, reordered or split senses");
    Check(w.Source.Contains("WikDict") && w.Source.Contains("FreeDict"), "source attribution missing");
    Check(w.Senses is IList<string> { IsReadOnly: true }, "result list is mutable");
    Check(Find("bank", en)!.Senses.Single()=="（金融）银行；可办理存贷款","punctuation inside a single attested explanation was split");
    Check(Find("blank", en) is null,"empty definitions should fall through");
});
Add("English exact case precedes title-case fallback; capitals and mixed forms do not fold", () => {
    Check(Find("US", en)!.Senses.Single()=="美国" && Find("us", en)!.Senses.Single()=="我们（宾格）","US/us confused");
    Check(Find("WE", en) is null && Find("We", en)!.Senses.Single()=="我们","all caps folded or title-case failed");
    Check(Find("Polish", en)!.Senses.Single()=="波兰的" && Find("polish", en)!.Senses.Single()=="擦亮","proper word lost");
    Check(Find("iOS", en)!=null && Find("ios", en)==null && Find("iOs", en)==null, "mixed-case headword conflated");
});
Add("Attribution belongs to the headword; tags are never presented as senses", () => {
    foreach (var (tag,expected) in new[] { ("wordnet","WordNet 英汉词典"),("wikdict","WikDict / FreeDict 英汉词典"),
        ("wordnet+edited","WordNet · Translate 校订"),("wikdict+edited","WikDict / FreeDict · Translate 校订"),
        ("edited","Translate 项目校订"),("unknown","内置英汉词库") }) {
        var idx=new WordDictionaryIndex(Encoding.UTF8.GetBytes($"key\t@src={tag}\t义项一\t义项二"));
        var entry=WordDictionary.Lookup("key",en,_=>idx)!;
        Check(entry.Source==expected && entry.Senses.SequenceEqual(["义项一","义项二"]), "wrong attribution for "+tag);
    }
    var empty=new WordDictionaryIndex(Encoding.UTF8.GetBytes("key\t@src=wordnet\nother\t@src=edited\t "));
    Check(WordDictionary.Lookup("key",en,_=>empty)==null && WordDictionary.Lookup("other",en,_=>empty)==null,"source name was treated as a definition");
});
Add("Word-internal apostrophes, hyphens and canonical Latin spelling", () => {
    foreach (var v in new[]{"can't","Can’t","canʼt"}) Check(Find(v,en)!.Senses.Single()=="不能",v);
    foreach (var v in new[]{"co-op","co‐op","co‑op"}) Check(Find(v,en)!.Senses.Single()=="合作社",v);
    Check(Find("cafe\u0301",en)!.Senses.Single()=="咖啡馆","NFC-normalized headword missing");
    Check(Find("COVID-19",en)!=null && Find("covid-19",en)==null,"case-sensitive alphanumeric headword broken");
    foreach (var v in new[]{"'word'","–co-op","co—op","co--op","co-op-","'","abc/def","we's."}) Check(Find(v,en)==null,v);
});
Add("Han must be one complete attested headword; the other lookup direction never fabricates a match", () => {
    Check(Find(" 银行 ",zh)!.Senses.Single()=="bank (financial institution)","Chinese whole word missing");
    Check(Find("行",zh)!.Senses.SequenceEqual(["[háng] profession","[xíng] to go"]), "readings were folded");
    Check(Find("北京大学",zh)!=null && Find("𠀀",zh)!=null,"attested long or supplementary-plane Han word missing");
    foreach(var v in new[]{"去银行办事","银行吗？","电路。","银行 开门","你好！","收拾，整理","bank","API接口","123"})
        Check(Find(v,zh)==null,"unexpected Han match for "+v);
    Check(Find("银行",en)==null && Find("bank",zh)==null && Find("word",(TargetLanguage)100)==null,"wrong language direction");
    Check(Find("行",zh)!.Source.Contains("CC-CEDICT"),"Chinese source missing");
});
Add("Reject punctuation, text snippets, paths and URLs without touching either index", () => {
    int loads=0;
    foreach(var v in new string?[]{null,""," ","given name","bank.","Where is the bank?","word\nword","https://bank.example",@"C:\word",
            "word@example.org","bank.md","[word]","word_2","😀","''word","we—go","123",new string('\ud800',1)})
        Check(WordDictionary.Lookup(v,en,_=>{loads++;return fixture;})==null, "unexpected match");
    Check(loads==0,"non-word input unnecessarily loaded the dictionary");
});
Add("A frequently used word is never cut to the first few definitions", () => {
    string[] all=Enumerable.Range(1,75).Select(i=>"meaning "+i).ToArray();
    var idx=new WordDictionaryIndex(Encoding.UTF8.GetBytes("key\t"+string.Join('\t',all)));
    Check(WordDictionary.Lookup("key",en,_=>idx)!.Senses.SequenceEqual(all),"sense list unexpectedly truncated");
});
Add("Compressed resource reader accepts UTF-8 and preserves the final entry without newline", () => {
    using var packed=new MemoryStream();
    using(var gz=new GZipStream(packed,CompressionLevel.Optimal,true)) gz.Write(Encoding.UTF8.GetBytes("a\tfirst\n银行\tbank"));
    packed.Position=0;var idx=WordDictionaryIndex.ReadGzip(packed);
    Check(idx.Find("银行","source")!.Senses.Single()=="bank","last entry lost");
    using var truncated=new MemoryStream([1,2,3]);
    try { WordDictionaryIndex.ReadGzip(truncated); throw new Exception("corrupt gzip unexpectedly accepted"); }
    catch(InvalidDataException) {}
});
Add("Published dictionaries are embedded and return usable entries in both directions", () => {
    var assembly=typeof(WordDictionary).Assembly;
    var names=assembly.GetManifestResourceNames();
    Check(names.Contains("Translate.Core.WordData.words-en-zh.tsv.gz") && names.Contains("Translate.Core.WordData.words-zh-en.tsv.gz"),"missing embedded dictionary resource");
    var clock=Stopwatch.StartNew();
    var bank=WordDictionary.Lookup("bank",en);
    var forwardMs=clock.ElapsedMilliseconds;
    var chinese=WordDictionary.Lookup("银行",zh);
    var reverseMs=clock.ElapsedMilliseconds-forwardMs;
    Check(bank?.Senses.Count>=2 && bank.Source.Length>0 && bank.Source!="内置英汉词库","real polysemous English headword or per-entry attribution missing");
    Check(chinese?.Senses.Any(s=>s.Contains("bank",StringComparison.OrdinalIgnoreCase))==true && chinese.Source.Contains("CC-CEDICT"),"Chinese bank sense or attribution missing");
    Check(bank!.Senses.Distinct(StringComparer.Ordinal).Count()==bank.Senses.Count && bank.Senses.All(s=>!string.IsNullOrWhiteSpace(s)),"duplicate or empty English senses");
    foreach(var (s,t) in new[]{("go to the bank",en),("我明天要去银行办理转账",zh),("xzyzzpqqq",en),("https://www.example.com",en)})
        Check(WordDictionary.Lookup(s,t)==null,"unexpected whole-phrase or OOV dictionary hit");
    // Verify the actual generated database, not just the synthetic decoder examples.
    var tags=new Dictionary<string,string> {
        ["@src=wordnet"]="WordNet 英汉词典", ["@src=wikdict"]="WikDict / FreeDict 英汉词典",
        ["@src=wordnet+edited"]="WordNet · Translate 校订", ["@src=wikdict+edited"]="WikDict / FreeDict · Translate 校订",
        ["@src=edited"]="Translate 项目校订"
    };
    var verifiedTags=new HashSet<string>();int englishRows=0;
    using var resource=assembly.GetManifestResourceStream("Translate.Core.WordData.words-en-zh.tsv.gz")!;
    using var reader=new StreamReader(new GZipStream(resource,CompressionMode.Decompress),new UTF8Encoding(false,true));
    while(reader.ReadLine() is { } line) {
        var fields=line.Split('\t');
        Check(fields.Length>=3 && tags.ContainsKey(fields[1]),"missing or unknown source tag in English resource");
        englishRows++;
        if(verifiedTags.Contains(fields[1]) || !fields[0].All(char.IsAsciiLetter)) continue;
        var word=WordDictionary.Lookup(fields[0],en);
        Check(word?.Source==tags[fields[1]] && word.Senses.SequenceEqual(fields.Skip(2).Select(s=>s.Trim()).Where(s=>s.Length>0).Distinct(StringComparer.Ordinal)),
            "packaged headword dropped a sense or credited a different dictionary: "+fields[0]);
        verifiedTags.Add(fields[1]);
    }
    Check(verifiedTags.Contains("@src=wordnet") && verifiedTags.Contains("@src=wikdict") && verifiedTags.Any(t=>t.EndsWith("edited")),
        "missing a WordNet, supplemental WikDict or project-edited sample");
    Console.WriteLine($"  Checked provenance for {englishRows:N0} English headword rows and verified all senses for samples from {verifiedTags.Count} source categories.");
    Console.WriteLine($"  Cold lookup: English {forwardMs} ms, Chinese {reverseMs} ms. bank has {bank.Senses.Count} attested sense(s).");
});
Add("Common real words distinguish case, meaning, pronunciation and genuine single senses", () => {
    var country=WordDictionary.Lookup("US",en)!;
    var people=WordDictionary.Lookup("us",en)!;
    Check(country.Senses.Any(s=>s.Contains("美利坚合众国")) && people.Senses.Any(s=>s.Contains("我们")) &&
        !country.Senses.SequenceEqual(people.Senses), "real US/us acronyms and pronouns confused");
    Check(country.Source.Contains("WikDict") && people.Source.Contains("WikDict"), "supplemental source mislabeled");
    var pronoun=WordDictionary.Lookup("I",en)!;
    Check(pronoun.Senses[0].Contains("代词") && pronoun.Senses[0].Contains("我"), "I lost its ordinary pronoun meaning");
    var bank=WordDictionary.Lookup("bank",en)!;
    Check(bank.Source.Contains("校订") && bank.Senses.Any(s=>s.Contains("银行")) && bank.Senses.Any(s=>s.Contains("河岸")),
        "common geographical and financial senses or editorial attribution lost");
    var charge=WordDictionary.Lookup("charge",en)!;
    Check(charge.Senses.Any(s=>s.Contains("电荷")) && charge.Senses.Any(s=>s.Contains("收费") || s.Contains("费用")),
        "technical and everyday senses should both be available");
    var row=WordDictionary.Lookup("行",zh)!;
    Check(row.Senses.Any(s=>s.StartsWith("xíng")) && row.Senses.Any(s=>s.StartsWith("háng")), "Chinese polyphone lacks distinguishable readings");
    Check(WordDictionary.Lookup("电路",zh)!.Senses.SequenceEqual(["electric circuit"]), "single-sense entry was padded or corrupted");
    Check(WordDictionary.Lookup("意思",zh)!.Senses.All(s=>s!="个"), "classifier metadata is not an English meaning");
    foreach (var prep in new[] { "over", "under", "above", "below" })
        Check(WordDictionary.Lookup(prep,en)!.Senses.Any(s=>s.StartsWith("介词")), "missing common preposition: "+prep);
});
int failed=0;
foreach(var (name,test) in tests)
{
    try {test();Console.WriteLine("PASS "+name);}
    catch(Exception e){failed++;Console.Error.WriteLine("FAIL "+name+"\n"+e);}
}
Console.WriteLine($"{tests.Count-failed}/{tests.Count} offline dictionary checks passed.");
return failed==0?0:1;
