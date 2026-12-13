using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Siyue;
using S = Siyue.SeasonalHandouts;

// Runs against the eight private pilot rows. No environment, network client, printer,
// database or saved outlines are used. Temporary simulation statuses are not sign-off.
static class LocalArchive
{
    const string Prefix="math.junior.coordinates.";
    static string Card(string name)=>Prefix+name;
    static void Check(bool ok,string step) { if(!ok) throw new Exception("Local archive audit: "+step); }

    public static async Task Run(string packPath,string library,string tagsPath)
    {
        var pack=Json.Read<S.CurriculumPack>(File.ReadAllText(packPath));
        S.ValidateCurriculum(pack);
        var draft=Json.Read<S.ArchiveTags>(File.ReadAllText(tagsPath));
        var real=Json.Read<S.Catalog>(File.ReadAllText(Path.Combine(library,"catalog.json")));
        Check(draft.Tags.Length==8 && draft.Tags.All(t=>t.Status=="draft") && draft.CurriculumVersion==pack.Version,
            "expected the pilot draft, not a signed package");
        var tags=draft.Tags.Select(t=>t with{Status="approved",ReviewedBy="offline-rehearsal-only"}).ToArray();
        var expected=new[]{Card("plot"),Card("quadrant"),Card("quadrant"),Card("quadrant"),
            Card("axis"),Card("axis"),Card("axis"),"math.junior.axis-distance"};
        Check(tags.Select(t=>t.Primary).SequenceEqual(expected),"pilot fixture order");
        Check(tags[3].RequiredSkills.Contains("math.junior.square-nonnegative") &&
            tags.Skip(4).Take(3).All(t=>t.RequiredSkills.Contains("math.junior.linear-equation")) &&
            tags[7].Supporting.Contains(Card("quadrant")),"independent prerequisite and primary/secondary cases");
        var blocks=tags.ToDictionary(t=>t.BlockId,t=>real.Blocks[t.BlockId]);
        var catalog=real with {Blocks=blocks,Modules=new(real.Modules
            .Where(x=>x.Value.BlockIds.All(blocks.ContainsKey)),StringComparer.Ordinal)};
        var temp=Directory.CreateTempSubdirectory("siyue-local-archive-");
        try {
            var home=temp.FullName;
            var images=Directory.CreateDirectory(Path.Combine(home,"images")).FullName;
            foreach(var t in tags) {
                var block=blocks[t.BlockId];
                Check(string.Equals(S.ArchiveContentDigest(block,Path.Combine(library,"images")),t.Digest,StringComparison.OrdinalIgnoreCase),
                    $"source hash for sample {Array.IndexOf(tags,t)+1}");
                foreach(var image in block.Images) File.Copy(Path.Combine(library,"images",image.Name),Path.Combine(images,image.Name),true);
            }
            File.WriteAllText(Path.Combine(home,"catalog.json"),Json.Write(catalog));
            var evidence=Path.Combine(home,"pack.json");
            var tagFile=Path.Combine(home,"tags.json");
            File.WriteAllText(evidence,Json.Write(pack with{Cards=pack.Cards.Select(c=>c with{
                Status="approved",ReviewedBy="offline-rehearsal-only"}).ToArray()}));
            var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["SeasonalHandouts:Enabled"]="true",["SeasonalHandouts:Catalog"]=home,
                ["SeasonalHandouts:Drafts"]=Path.Combine(home,"drafts"),["SeasonalHandouts:CurriculumEnabled"]="true",
                ["SeasonalHandouts:CurriculumPack"]=evidence,["SeasonalHandouts:CurriculumTags"]=tagFile,
                ["LearningAi:Endpoint"]="https://api.xiaomimimo.com/v1/chat/completions",["LearningAi:ApiKey"]="never-sent",
                ["LearningAi:Model"]="local-test-double",
            }).Build();
            var svc=new S(cfg);
            foreach (var edition in pack.Editions) {
                File.WriteAllText(tagFile,Json.Write(draft));
                await Probe(edition,"quadrant",false,[],false);
                File.WriteAllText(tagFile,Json.Write(draft with{Tags=tags}));
                await Probe(edition,"quadrant",true,[1,2],true);
                await Probe(edition,"quadrant",false,[1],true);
                await Probe(edition,"quadrant",false,[1],false,forceReject:true);
                await Probe(edition,"plot",true,[0],false);
                await Probe(edition,"axis",true,[],false);
                await Probe(edition,"read",true,[],false);
            }
            var changed=Path.Combine(images,blocks[tags[1].BlockId].Images[0].Name);
            File.AppendAllText(changed,"offline-integrity-test");
            await Probe(pack.Editions[0],"quadrant",false,[],false);
            Console.WriteLine("PASS 8 archive digest checks; 15 local cases across both editions; mixed reuse, visual-only exclusion, prereq/auxiliary exclusion, review rejection and fresh fallback; 0 network requests.");

            async Task Probe(S.CurriculumEdition edition,string name,bool vision,int[] indices,bool reuse,bool forceReject=false) {
                var ids=indices.Select(i=>tags[i].BlockId).ToHashSet();
                cfg["LearningAi:Vision"]=vision?"true":"false";
                var key=edition.Grade==7?"7-春-A":"8-春-A";
                var owner=Guid.NewGuid();
                var plan=svc.Outline(owner,key).Plan;
                var number=1;
                var lecture=new S.Lecture(number,"坐标系本地抽检","","manual",null,
                    [new("坐标范围","",null,Card(name))],pack.Units.Single(u=>u.EditionId==edition.Id).Id);
                var saved=svc.Save(owner,key,new(0,plan with{EditionId=edition.Id,Lectures=[lecture]}));
                var rounds=0; var reviews=0;
                var f=new Factory(j=>{
                    if(j.GetProperty("stage").GetString()=="selection") {
                        var slot=j.GetProperty("slots")[0];
                        var offered=slot.GetProperty("parts").EnumerateArray().Select(x=>x.GetProperty("id").GetString()!).ToHashSet();
                        Check(offered.SetEquals(rounds==0?ids:[]),$"candidate set for {name}/{vision}/{rounds}");
                        Check(slot.GetProperty("wholeModules").GetArrayLength()==0,"incomplete historical module offered whole");
                        var old=(reuse || forceReject)&&rounds==0?tags[1].BlockId:null;
                        rounds++;
                        if(name!="quadrant") throw new AuditStop(); // Scope/candidate-only tests for other cards.
                        return new {slots=new[]{new {id="m1",objective="用坐标分量的符号判断象限",parts=new[]{
                            new {role="knowledge",text=(string?)"横坐标为正表示在纵轴右侧，纵坐标为正表示在横轴上方。",solution=(string?)null,blockId=(string?)null},
                            new {role="example",text=old is null?"判断点（5，7）所在的象限。":null,solution=old is null?"两分量均为正，在第一象限。":null,blockId=old},
                            new {role="exercise",text=(string?)"判断点（−4，−6）所在的象限。",solution=(string?)"两分量均为负，在第三象限。",blockId=(string?)null},
                        }}}};
                    }
                    var items=j.GetProperty("modules")[0].GetProperty("parts");
                    Check(items.GetArrayLength()==3 && (items[1].GetProperty("source").ValueKind!=JsonValueKind.Null)==
                        ((reuse || forceReject) && reviews==0),"independent review did not get the proposed material");
                    var reject=forceReject && reviews++==0;
                    return new {modules=new[]{new{id="m1",scope=true,sequence=true,parts=new[]{1,2,3}.Select(n=>new{
                        number=n,topic=true,level=true,complete=!(n==2&&reject),math=true,distinct=true,
                        worked=n==1?null:"按分量的正负核对所在的象限。"
                    })}}};
                });
                try {
                    var output=await svc.Generate(owner,key,number,saved.Revision,cfg,f,default);
                    var parts=output.Modules.Single().Parts;
                    Check(name=="quadrant" && parts.Length==3 && parts.Any(x=>x.Images.Length>0)==reuse &&
                        f.Requests==(forceReject?4:2),"mixed/fallback output or independent review count");
                } catch (AuditStop) when(name!="quadrant" && rounds==1 && f.Requests==1) {}
            }
        } finally { temp.Delete(true); }
    }

    sealed class AuditStop:Exception;
}
