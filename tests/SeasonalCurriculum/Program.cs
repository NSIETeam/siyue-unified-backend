using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Siyue;
using S = Siyue.SeasonalHandouts;

if (args is [var packPath, "--local-archive", var catalogPath, var tagsPath]) {
    await LocalArchive.Run(packPath,catalogPath,tagsPath);
    return;
}
if (args.Length is <1 or >2 || args.Length==2 && args[1]!="--live-synthetic")
    throw new ArgumentException("Usage: SeasonalCurriculum <coordinates-pilot.json> [--live-synthetic | --local-archive <library-directory> <draft-tags.json>]");
var live=args.Length==2;
var pack=Json.Read<S.CurriculumPack>(File.ReadAllText(args[0]));
S.ValidateCurriculum(pack);
var fixture=Directory.CreateTempSubdirectory("seasonal-kg-");
try { await Run(fixture.FullName,pack,live); }
finally { fixture.Delete(true); }

static async Task Run(string dir,S.CurriculumPack pack,bool live)
{
    const string quad="math.junior.coordinates.quadrant", source="fixture";
    const string axis="math.junior.coordinates.axis", plot="math.junior.coordinates.plot", read="math.junior.coordinates.read";
    var paths=pack.Links.Where(l=>l.CardId==quad).ToArray();
    Assert(paths.Length==2 && paths.All(l=>l.Status=="body-verified") &&
        paths.Any(l=>l.Page==new S.CurriculumPage(37,46)) &&
        paths.Any(l=>l.Page==new S.CurriculumPage(66,ReaderPage:74)),"exact printed/PDF/reader locators");
    Expect(503,()=>S.ValidateCurriculum(pack with {Links=[paths[0] with {Page=null}]}));
    var approved=pack with {Cards=[..pack.Cards.Select(c=>c with {Status="approved",ReviewedBy="synthetic-test-only"})]};
    var originalId="b111111111111111111-m1-r3-i1";
    var src=new S.SourceModule("source","象限符号","试题",1,1,source,[originalId],new(){["example"]=1});
    var image=new S.PageImage(originalId+"-p1.jpg",1);
    var excerpt="练习：已知点（3，−2）的坐标，判断它所在的象限。";
    var block=new S.Block(originalId,src.Id,"example","合成象限例题",excerpt,[image],excerpt);
    var emptyLecture=new S.Lecture(1,"坐标系合成试点","","manual",null,[]);
    var plans=(from g in new[]{7,8,9}
               from se in new[]{"春","寒","秋","暑"}
               from t in new[]{"A","S","S+"}
               select new S.Plan($"{g}-{se}-{t}",g,se,t,[emptyLecture])).ToArray();
    var catalog=new S.Catalog(3,new(){[source]=new(source,"合成题源",8,"暑","A","",0)},
        new(){[src.Id]=src},new(){[originalId]=block},plans,new());
    var imgDir=Directory.CreateDirectory(Path.Combine(dir,"images")).FullName;
    var file=Path.Combine(imgDir,image.Name);
    // Only text-mode mock review uses this placeholder. No bytes are sent to the live service.
    File.WriteAllBytes(file,[0xff,0xd8,0xff,0xd9]);
    File.WriteAllText(Path.Combine(dir,"catalog.json"),Json.Write(catalog));
    var packFile=Path.Combine(dir,"scope.json");
    var tagsFile=Path.Combine(dir,"tags.json");
    var tag=new S.ArchiveTag(originalId,quad,[],[],"approved",S.ArchiveContentDigest(block,imgDir)!,"synthetic-test-only");
    var cfg=new ConfigurationBuilder().AddEnvironmentVariables().AddInMemoryCollection(new Dictionary<string,string?> {
        ["SeasonalHandouts:Enabled"]="true",["SeasonalHandouts:Catalog"]=dir,["SeasonalHandouts:Drafts"]=Path.Combine(dir,"drafts"),
        ["SeasonalHandouts:CurriculumEnabled"]="true",["SeasonalHandouts:CurriculumPack"]=packFile,
        ["SeasonalHandouts:CurriculumTags"]=tagsFile,["LearningAi:Vision"]="false",
    }).Build();
    if (!live) {
        cfg["LearningAi:Endpoint"]="https://api.xiaomimimo.com/v1/chat/completions";
        cfg["LearningAi:ApiKey"]="synthetic";
        cfg["LearningAi:Model"]="synthetic";
    }
    var svc=new S(cfg);
    var owner=Guid.NewGuid();
    S.SavePlan Draft(string key,int edition,string id,int rev=0, string? wrongProgress=null) {
        var p=svc.Outline(owner,key).Plan;
        var e=pack.Editions[edition];
        var u=pack.Units.Single(u=>u.EditionId==e.Id);
        return new(rev,p with {EditionId=e.Id,
            Lectures=[emptyLecture with {ProgressUnitId=wrongProgress??u.Id,
                Modules=[new("自定义备用标题",live?"只用本卡已准许技能；题意及网格条件用文本写全。":"",null,id)]}]});
    }
    const string key="8-暑-A";
    File.WriteAllText(packFile,Json.Write(pack));
    File.WriteAllText(tagsFile,Json.Write(new S.ArchiveTags(1,pack.Version,[])));
    var first=svc.Save(owner,key,Draft(key,0,quad));
    var never=new Factory(_=>throw new Exception("must not call model"));
    await ExpectAsync(422,()=>svc.Generate(owner,key,1,first.Revision,cfg,never,default));
    Expect(422,()=>svc.Save(owner,key,Draft(key,1,quad,first.Revision,first.Plan.Lectures[0].ProgressUnitId)));
    var switched=svc.Save(owner,key,Draft(key,1,quad,first.Revision));
    Assert(switched.Plan.Lectures[0].Modules[0].CardId==quad,"preserve card on version switch");
    File.WriteAllText(packFile,Json.Write(approved));
    if (live)
    {
        // Auth comes only from the operator's approved environment. Empty tag bank => no old material.
        File.WriteAllText(tagsFile,Json.Write(new S.ArchiveTags(1,pack.Version,[])));
        var groups=new[]{("8-暑-A",1,quad),("7-春-S",0,axis),("7-暑-S+",0,read),("8-春-S",1,plot)};
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var failed=0;
        foreach (var row in groups)
            if (!await Probe(row)) failed++;
        if (failed>0) throw new Exception($"{failed} live synthetic cases did not pass");
        return;

        async Task<bool> Probe((string key,int edition,string id) row) {
            var sv=svc.Save(owner,row.key,Draft(row.key,row.edition,row.id,svc.Outline(owner,row.key).Revision));
            var begin=System.Diagnostics.Stopwatch.StartNew();
            try {
                var result=await svc.Generate(owner,row.key,1,sv.Revision,cfg,new LiveFactory(),deadline.Token);
                ValidateOutput(result,row.id);
                Assert(result.Modules.Single().Parts.All(p=>p.Images.Length==0),"live test sent old material");
                Console.WriteLine($"PASS {row.id} {row.key} mode=compose independent_review=true elapsed_s={(int)begin.Elapsed.TotalSeconds}");
                return true;
            } catch(ApiException e) {
                Console.WriteLine($"FAIL {row.id} {row.key} status={e.Status} after_s={(int)begin.Elapsed.TotalSeconds} reason={e.Message}");
                return false;
            }
        }
    }
    await Scenario(expectCandidate:false);
    File.WriteAllText(tagsFile,Json.Write(new S.ArchiveTags(1,pack.Version,[tag])));
    await Scenario(expectCandidate:true);
    File.AppendAllText(file,"changed");
    await Scenario(expectCandidate:false);
    cfg["SeasonalHandouts:CurriculumEnabled"]="false";
    await ExpectAsync(422,()=>svc.Generate(owner,key,1,switched.Revision,cfg,never,default));
    Console.WriteLine("PASS both edition locators, draft and version gates, candidate hashing, no-candidate composition and independent review");

    async Task Scenario(bool expectCandidate) {
        var f=new Factory(payload=>{
            if(payload.GetProperty("stage").GetString()=="selection") {
                var slot=payload.GetProperty("slots")[0];
                Assert(slot.GetProperty("parts").GetArrayLength()==(expectCandidate?1:0),"candidate not tag/hash-gated");
                Assert(slot.GetProperty("card").GetProperty("cardId").GetString()==quad,"lost card boundary");
                return new {slots=new[]{new {id="m1",objective="能用横纵坐标符号判断象限",parts=new[]{
                    new {role="knowledge",text=(string?)"用横坐标符号区分左右，用纵坐标符号区分上下。",solution=(string?)null,blockId=(string?)null},
                    expectCandidate?new {role="example",text=(string?)null,solution=(string?)null,blockId=(string?)originalId}:
                        new {role="example",text=(string?)"点（4，2）属于哪个象限？",solution=(string?)"横纵坐标均为正，所以在第一象限。",blockId=(string?)null},
                    new {role="exercise",text=(string?)"点（−3，−5）属于哪个象限？",solution=(string?)"横纵坐标均为负，所以在第三象限。",blockId=(string?)null},
                }}}};
            }
            Assert(payload.GetProperty("modules")[0].GetProperty("card").GetProperty("cardId").GetString()==quad,"lost review boundary");
            return new {modules=new[]{new {id="m1",scope=true,sequence=true, parts=new[]{1,2,3}.Select(n=>new{
                number=n,topic=true,level=true,complete=true,math=true,distinct=true,worked=n==1?null:"合成复核证据：依照横纵坐标符号判断。"
            })}}};
        });
        ValidateOutput(await svc.Generate(owner,key,1,switched.Revision,cfg,f,default),quad);
        Assert(f.Requests==2,"expected separate select/review passes");
    }
}

static void ValidateOutput(S.GeneratedLecture result,string card) {
    var m=result.Modules.Single();
    Assert(m.CardId==card && m.Mode=="compose" && !string.IsNullOrWhiteSpace(m.Objective)
        && new[]{"knowledge","example","exercise"}.All(role=>m.Parts.Any(p=>p.Role==role)),
        "not a complete card-aligned module");
}
static void Assert(bool ok,string what) { if(!ok) throw new Exception(what); }
static void Expect(int status,Action act) {
    try { act(); } catch(ApiException e) when(e.Status==status) {return;}
    throw new Exception($"expected {status}");
}
static async Task ExpectAsync(int status,Func<Task> act) {
    try { await act(); } catch(ApiException e) when(e.Status==status) {return;}
    throw new Exception($"expected {status}");
}
sealed class Factory(Func<JsonElement,object> reply):IHttpClientFactory {
    public int Requests {get;private set;}
    public HttpClient CreateClient(string name)=>new(new Fake(async(r,c)=>{
        Requests++;
        using var input=JsonDocument.Parse(await r.Content!.ReadAsStringAsync(c));
        var content=input.RootElement.GetProperty("messages")[1].GetProperty("content");
        var text=(content.ValueKind==JsonValueKind.Array?content[0].GetProperty("text"):content).GetString()!;
        using var payload=JsonDocument.Parse(text);
        return new(HttpStatusCode.OK){Content=JsonContent.Create(new {
            choices=new[]{new {finish_reason="stop",message=new {content=Json.Write(reply(payload.RootElement))}}}
        })};
    }));
}
sealed class Fake(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> invoke):HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>invoke(request,ct);
}
sealed class LiveFactory:IHttpClientFactory {
    public HttpClient CreateClient(string name)=>new(ExternalModelClient.Handler());
}
