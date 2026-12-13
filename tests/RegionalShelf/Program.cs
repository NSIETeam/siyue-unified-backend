using Microsoft.Extensions.Configuration;
using Siyue;
using static System.Console;
using S=Siyue.SeasonalHandouts;

void Assert(bool value,string name) { if(!value) throw new Exception(name); }
var inferred=LibraryClassification.Infer("【佛山市】四年级培优班 上册");
Assert(inferred["region"].Single()=="佛山"&&inferred["grade"].Single()=="小学四年级"&&inferred["classType"].Single()=="培优班","real provenance must stay local/primary");
Assert(LibraryClassification.Infer("广州八年级培优S+班")["classType"].Single()=="S+","preserve S+");
Assert(LibraryClassification.Infer("西安初一超A班")["classType"].Single()=="超A","preserve separate tier");
var tags=LibraryClassification.Merge(new(){["classType"]=["A"],["region"]=["广州"]},
    new(){["classType"]=["培优","培优班"],["region"]=["佛山市"]});
Assert(tags["classType"].SequenceEqual(["培优班"])&&tags["region"].SequenceEqual(["佛山"]),"normalization and confirmed precedence");
Assert(LibraryClassification.Matches(tags,new(){["classType"]=["培优"]}),"legacy filter compatibility");
var formats=LibraryShelfFormats.Group([
    new("a","同名.pdf","source",["2025/第1册/同名.pdf"]),
    new("b","同名.wsd","source",["2025/第1册/同名.wsd"]),
    new("c","同名.wsd","source",["2026/第1册/同名.wsd"]),
    new("d","同名.wsd","another-region",["2025/第1册/同名.wsd"]),
    new("e","版本.pdf","source",["2025/终稿/版本.pdf","2025/一稿/版本.pdf"]),
    new("f","版本.wsd","source",["2025/终稿/版本.wsd"]),
    new("g","版本.wsd","source",["2025/一稿/版本.wsd"])
]);
Assert(formats.Length==6&&formats.Single(f=>f.Primary=="a").Members.SequenceEqual(["a","b"]),"paired format, separate origins/scope and ambiguous releases");
WriteLine("PASS synthetic tag normalization, legacy filters and provenance pairing.");

var dir=Directory.CreateTempSubdirectory("siyue-regional-shelf-");
try {
    var plans=(from g in new[]{7,8,9} from se in new[]{"春","寒","秋","暑"} from tier in new[]{"A","S","S+"}
        select new S.Plan($"{g}-{se}-{tier}",g,se,tier,[])).ToArray();
    var books=new Dictionary<string,S.Book> {
        ["g1"]=new("g1","广州初二春季培优S班",8,"春","S","广州",2025,[new(1,"勾股定理",2)]),
        ["g2"]=new("g2","广州初二春季培优S班下册",8,"春","S","广州",2026,[new(2,"平行四边形",3)]),
        ["gplus"]=new("gplus","广州初二春季培优S+班",8,"春","S+","广州",2026,[new(1,"综合训练",2)]),
        ["j"]=new("j","济南初二春季培优S班",8,"春","S","济南",2026,[new(1,"一次函数",5)]),
        ["no"]=new("no","济南初二春季数学",8,"春","","济南",2026,[new(2,"几何",8)]),
        ["practice"]=new("practice","济南初二春季必刷",8,"春","S","济南",2026,[new(3,"速度竞赛",4)]),
        ["f"]=new("f","佛山初二春季培优S班",8,"春","S","佛山",2026,[new(3,"统计",4)])
    };
    var modules=books.Values.ToDictionary(b=>b.Id,b=>{var lecture=b.Lectures!.Single();return new S.SourceModule(b.Id,lecture.Title,lecture.Title,
        lecture.No,lecture.Page,b.Id,[],new());});
    File.WriteAllText(Path.Combine(dir.FullName,"catalog.json"),Json.Write(new S.Catalog(3,books,modules,new(),plans,new())));
    var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
         ["SeasonalHandouts:Enabled"]="true",["SeasonalHandouts:Catalog"]=dir.FullName,["SeasonalHandouts:Drafts"]=Path.Combine(dir.FullName,"drafts") }).Build();
    var svc=new S(cfg);
    var summary=System.Text.Json.JsonSerializer.SerializeToElement(svc.Summary(),new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    var slots=summary.GetProperty("plans").EnumerateArray().ToArray();
    Assert(slots.Length==40,"36 general + 4 real regional slots");
    Assert(slots.All(r=>r.GetProperty("region").GetString()!="佛山"),"resource region does not imply an enabled teaching slot");
    var owner=Guid.NewGuid();
    var gz=svc.Outline(owner,"广州-8-春-S").Plan;
    Assert(gz.Lectures.Select(l=>l.Title).SequenceEqual(["勾股定理","平行四边形"])&&gz.Lectures.All(l=>l.Origin.StartsWith("【广州】")),
        "merge same regional slot by lecture without leaking S+ / Jinan / Foshan");
    Assert(svc.Outline(owner,"济南-8-春-S").Plan.Lectures.Length==1,"practice not a teaching lecture source");
    Assert(!svc.Outline(owner,"济南-8-春-不分班型").Plan.Fallback,"neutral tier is a real slot");
    Assert(svc.Outline(owner,"8-春-A").Plan.Key=="8-春-A","legacy general ID stays valid");
    Assert(svc.Save(owner,gz.Key,new(0,gz)).Revision==1,"regional outline can be saved");
    try { svc.Save(owner,gz.Key,new(1,gz with{Region="济南"}));throw new Exception("cross-region save validated incorrectly"); }
    catch(ApiException e) when(e.Status==400) {}
    WriteLine("PASS regional slots, section stitching, independent tiers, original locator, and regional/legacy draft keys.");
} finally {dir.Delete(true);}
