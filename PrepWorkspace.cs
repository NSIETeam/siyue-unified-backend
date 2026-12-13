using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Siyue;

public sealed record PrepSource(string Id, string Title, string Subject, string Grade, string Version, bool Mine, string State);
public sealed record PrepSaved(int Revision, PrepDocument Document, DateTimeOffset UpdatedAt, string? RequestHash=null);
public sealed record PrepQuery(PrepEdit Edit, string Target, string Kind, int Offset = 0, string Search = "");
public sealed record PrepOption(PrepRef Pick, string Title, PrepModule? Module, PrepRow? Row);

public sealed class PrepWorkspace(Data db, Access access, IObjects objects, ResearchStore store, WordDocuments words,
    MaterialQuestionBank bank, LibraryWorkspace library, LibraryWorkspaceStore libraryStore, IHttpClientFactory clients)
{
    sealed record Source(PrepSource Info, string FileName, string Key, ResearchDraft? Draft = null, string? PreparedKey = null);
    Dictionary<string,Source>? sources;
    LibraryWorkspaceQuestion[]? questions;
    Dictionary<string,LibraryCustomQuestion> customQuestions=[];
    string OwnerDir => Path.Combine(store.OwnerDir(access.User.Id),"prep");
    string SaveDir(string id) => Path.Combine(OwnerDir,"copies",LibraryObjects.Sha(id));
    string ContentDir(string id,string version) => Path.Combine(OwnerDir,"content",LibraryObjects.Sha("prep-v1|"+id+"|"+version));
    static async Task<T> Read<T>(string path,CancellationToken ct) => Json.Read<T>(await File.ReadAllTextAsync(path,ct));
    static ApiException Missing() => new(404,"讲义或候选内容不存在，或当前账号无权查看");
    static ApiException Stale() => new(409,"内容版本已更新，请重新打开讲义或重选候选内容");

    async Task<Dictionary<string,Source>> Sources(CancellationToken ct)
    {
        if (sources != null) return sources;
        var result = new Dictionary<string,Source>();
        foreach (var draft in await store.List(access.User.Id,ct)) {
            var id = "mine-"+draft.Id;
            result[id] = new(new(id,draft.Title,draft.Subject,draft.Grade,draft.Revision.ToString(),true,draft.State),draft.FileName,"",draft);
        }
        var originals = await TeacherOriginals.Query(db,access.User).ToListAsync(ct);
        var bound = access.User.Role=="admin" ? await db.Courses.Select(c=>c.Id).ToArrayAsync(ct)
            : await TeacherLibraryAccess.BoundCourses(db,access.User.Id).Distinct().ToArrayAsync(ct);
        var ids = originals.Select(s=>s.CourseId).Concat(bound).Distinct().ToArray();
        var courses = await db.Courses.IgnoreQueryFilters().Where(c=>ids.Contains(c.Id)).ToDictionaryAsync(c=>c.Id,c=>c.Name,ct);
        var uploads = await TeacherLibraryAccess.UploadedHandouts(db,access.User.Id)
            .Concat(db.BookImports.Where(b=>b.StaffId==access.User.Id).Select(b=>b.Id))
            .Concat(db.Documents.Where(d=>d.StaffId==access.User.Id && d.MaterialKind=="handout").Select(d=>d.Id)).ToListAsync(ct);
        var ownIds = uploads.ToHashSet();
        var normalized=await TeacherLibraryAccess.Handouts(db,access.User).AsNoTracking()
            .Where(h=>h.NormalizedKey!="" && h.FileName.ToLower().EndsWith(".pdf"))
            .Select(h=>new {h.Id,h.NormalizedKey,h.Revision}).ToDictionaryAsync(h=>h.Id,ct);
        void Add(string id,string title,string file,string key,string version,Guid course,bool mine) {
            var tags = LibraryClassification.Infer(file,courses.GetValueOrDefault(course,""));
            var ext=Path.GetExtension(file).ToLowerInvariant();
            var supported=ext is ".docx" or ".doc" or ".pdf" or ".jpg" or ".jpeg" or ".png";
            result[id]=new(new(id,title,tags.GetValueOrDefault("subject")?.FirstOrDefault()??"",tags.GetValueOrDefault("grade")?.FirstOrDefault()??"",
                version,mine,supported?"ready":"original"),file,key);
        }
        foreach (var s in originals) {
            var id="upload-"+s.Id;
            var prepared=normalized.GetValueOrDefault(s.Id);
            Add(id,Path.GetFileNameWithoutExtension(s.FileName),s.FileName,s.Key,
                LibraryObjects.Sha(s.Version+"|"+s.Key+"|"+prepared?.Revision+"|"+prepared?.NormalizedKey),s.CourseId,ownIds.Contains(s.Id));
            if (prepared!=null) result[id]=result[id] with { PreparedKey=prepared.NormalizedKey };
        }
        foreach (var course in bound) {
            var manifest=await CourseMaterials.Read(objects,course,ct);
            foreach (var m in manifest.Materials.Where(m=>m.Role=="handout"))
                Add("library-"+m.Id,m.Title,m.FileName,m.ObjectKey,m.SourceSha256,course,false);
        }
        return sources=result;
    }
    async Task<Source> Allowed(string id,CancellationToken ct) =>
        (await Sources(ct)).GetValueOrDefault(id) ?? throw Missing();
    async Task<LibraryWorkspaceQuestion[]> Bank(CancellationToken ct) {
        if (questions!=null) return questions;
        customQuestions=(await libraryStore.Custom(access.User.Id,ct)).Where(q=>q.Confirmed).ToDictionary(q=>"t:"+q.Id);
        return questions=await library.Questions(ct);
    }
    static bool SameSubject(string a,string b) => a=="" || b=="" || b=="未标注" || a==b;
    public async Task<object> Catalog(CancellationToken ct) =>
        (await Sources(ct)).Values.Select(s=>new {source=s.Info,hasCopy=File.Exists(Path.Combine(SaveDir(s.Info.Id),"copy.json"))})
            .OrderByDescending(s=>s.hasCopy).ThenBy(s=>s.source.Title,StringComparer.Ordinal).ToArray();

    async Task<PrepDocument> Content(Source source,CancellationToken ct)
    {
        var s=source.Info;
        Guard.That(s.State=="ready","讲义尚未完成内容识别",409);
        var dir=ContentDir(s.Id,s.Version);
        var manifest=Path.Combine(dir,"document.json");
        if (File.Exists(manifest)) return await Read<PrepDocument>(manifest,ct);
        await using var gate=await ResearchStore.Lock(dir,".build.lock",ct);
        if (File.Exists(manifest)) return await Read<PrepDocument>(manifest,ct);
        var reader=new PrepDocuments(s.Id,s.Version,s.Subject);
        var master=Path.Combine(dir,"source.docx");
        (PrepDocument Document,Dictionary<string,ContentBlock[]> Previews) content;
        if (source.Draft is {} d) {
            var sourceDir=store.Dir(d.Owner,d.Id);
            var normalized=Path.Combine(sourceDir,"source.docx");
            // A fresh import has two revisions (processing and ready). Read original headings
            // before the legacy question-only import drops them. Edited drafts use their items.
            if (d.FileName.Length>0 && d.Revision==2 && d.History.Length==0 && File.Exists(normalized)) {
                var original=Path.Combine(sourceDir,"original.docx");
                var file=File.Exists(original)?original:normalized;
                File.Copy(file,master,true);
                content=reader.Word(master);
                if (!content.Document.Modules.Any(m=>m.Topic.Length>0) && !content.Document.Modules.SelectMany(m=>m.Rows).Any(r=>r.Question)
                    && d.Items.Length>0) {
                    content=new PrepDocuments(s.Id,s.Version,s.Subject).Personal(d);
                    File.Copy(normalized,master,true);
                }
            } else {
                content=reader.Personal(d);
                if (content.Previews.Count>0) File.Copy(normalized,master,true);
            }
        } else {
            var ext=Path.GetExtension(source.FileName).ToLowerInvariant();
            var work=Path.Combine(dir,Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try {
                var input=Path.Combine(work,"original"+(source.PreparedKey!=null?".docx":ext));
                await using(var stream=await objects.Get(source.PreparedKey??source.Key,ct))
                await using(var file=File.Create(input)) await stream.CopyToAsync(file,ct);
                if (ext is ".png" or ".jpg" or ".jpeg") {
                    var origin=new PrepRef(s.Id,s.Version,"original");
                    var row=new PrepRow("original",origin,false,"","","",[],true);
                    content=(new(s.Id,s.Version,[new("m1",origin,"","",[row])]),[]);
                    File.Copy(input,Path.Combine(dir,"original"+ext),true);
                } else {
                    var normalized=source.PreparedKey!=null?input:ext switch { ".docx"=>input, ".doc"=>await words.Convert(input,"docx",work,ct),
                        ".pdf"=>await words.NormalizePdfHandout(input,work,ct), _=>throw new ApiException(422,"此格式仅支持查看原文件") };
                    File.Copy(normalized,master,true);
                    content=reader.Word(master);
                }
            } finally {Directory.Delete(work,true);}
        }
        foreach(var (key,blocks) in content.Previews) await ResearchStore.Write(Path.Combine(dir,key+".json"),blocks,ct);
        await ResearchStore.Write(manifest,content.Document,ct);
        return content.Document;
    }

    async Task<PrepSaved?> Saved(string id,CancellationToken ct)
    {
        var path=Path.Combine(SaveDir(id),"copy.json");
        if (!File.Exists(path)) return null;
        var saved=await Read<PrepSaved>(path,ct);
        foreach(var origin in saved.Document.Modules.SelectMany(m=>m.Rows.Select(r=>r.Origin).Append(m.Origin)).DistinctBy(o=>(o.Source,o.Part))) {
            if(origin.Source=="bank") {
                if (!(await Bank(ct)).Any(q=>q.Question.Id==origin.Part)) throw Missing();
            } else await Allowed(origin.Source,ct);
        }
        return saved;
    }
    public async Task<object> Open(string id,CancellationToken ct)
    {
        var s=await Allowed(id,ct);
        var saved=await Saved(id,ct);
        return new {source=s.Info,revision=saved?.Revision??0,document=saved?.Document??await Content(s,ct)};
    }
    PrepRow BankRow(LibraryWorkspaceQuestion q)
    {
        var item=q.Question;
        var custom=customQuestions.GetValueOrDefault(item.Id);
        return new(item.Id,new("bank",item.Revision,item.Id),true,item.Text,custom?.Answer??"","",q.KnowledgePoints,custom==null || custom.ImageKey!=null);
    }
    static (PrepModule Group,PrepRow? Row) Target(PrepDocument d,string id,string kind)
    {
        if (kind=="module") {
            var module=d.Modules.SingleOrDefault(m=>m.Id==id && m.Topic.Length>0)??throw Stale();
            return (module,null);
        }
        Guard.That(kind=="question","替换类型无效");
        foreach(var m in d.Modules) if(m.Rows.FirstOrDefault(q=>q.Id==id && q.Question) is {} q) return (m,q);
        throw Stale();
    }
    async Task<PrepOption> Resolve(PrepRef pick,string kind,CancellationToken ct)
    {
        if (pick.Source=="bank" && kind=="question") {
            var q=(await Bank(ct)).FirstOrDefault(q=>q.Question.Id==pick.Part)??throw Missing();
            if (q.Question.Revision!=pick.Version) throw Stale();
            return new(pick,q.Question.SourceTitle,null,BankRow(q));
        }
        var src=await Allowed(pick.Source,ct);
        if(src.Info.Version!=pick.Version) throw Stale();
        var (module,row)=Target(await Content(src,ct),pick.Part,kind);
        return new(pick,src.Info.Title,row==null?module:null,row);
    }

    async Task<PrepDocument> Apply(Source src,PrepSaved? saved,PrepEdit edit,CancellationToken ct)
    {
        Guard.That(edit.Changes is {Length:<=200} && edit.Changes.All(c=>c!=null && c.Id!=Guid.Empty) &&
            edit.Changes.Select(c=>c.Id).Distinct().Count()==edit.Changes.Length,"替换记录无效");
        if (edit.Revision!=(saved?.Revision??0) || edit.SourceVersion!=src.Info.Version) throw Stale();
        var doc=saved?.Document??await Content(src,ct);
        foreach(var change in edit.Changes) {
            var (module,row)=Target(doc,change.Target,change.Kind);
            Guard.That(change.Picks is {Length:>0 and <=50} && change.Picks.All(p=>p!=null) && change.Picks.Distinct().Count()==change.Picks.Length,"请选择有效候选");
            var options=new List<PrepOption>();
            foreach(var pick in change.Picks) {
                Guard.That(pick.Source!=doc.Source,"请选择其他讲义或题库中的候选内容");
                var option=await Resolve(pick,change.Kind,ct);
                var subject=pick.Source=="bank" ? (await Bank(ct)).First(q=>q.Question.Id==pick.Part).Question.Subject
                    : (await Allowed(pick.Source,ct)).Info.Subject;
                Guard.That(SameSubject(src.Info.Subject,subject),"候选内容的学科不匹配");
                if (row!=null) {
                    var topics=row.Knowledge.Append(module.Topic).Where(t=>t.Length>0).Distinct().ToArray();
                    var q=option.Row!;
                    Guard.That(q.Origin!=row.Origin && (topics.Length==0 || topics.Intersect(q.Knowledge).Any() ||
                        topics.Any(t=>q.Text.Contains(t))),"候选题与所选知识点不匹配");
                }
                options.Add(option);
            }
            var prefix=change.Id.ToString("N")+"-";
            PrepModule replacement;
            if (row==null) {
                var candidate=options[0].Module;
                Guard.That(options.Count==1 && candidate!=null && candidate.Topic==module.Topic && candidate.Origin.Source!=doc.Source && candidate.Origin!=module.Origin,"请选择其他讲义中同知识点的完整模块");
                replacement=candidate! with {Id=module.Id, Rows=candidate.Rows.Select((r,i)=>r with {Id=prefix+i}).ToArray()};
            } else {
                var index=Array.IndexOf(module.Rows,row);
                var newRows=options.Select((o,i)=>o.Row! with {Id=prefix+i});
                replacement=module with {Rows=[..module.Rows.Take(index),..newRows,..module.Rows.Skip(index+1)]};
            }
            doc=doc with {Modules=doc.Modules.Select(m=>m.Id==module.Id?replacement:m).ToArray()};
        }
        return doc;
    }
    public async Task<object> Preview(string id,PrepEdit edit,CancellationToken ct) =>
        await Apply(await Allowed(id,ct),await Saved(id,ct),edit,ct);
    public async Task<object> Save(string id,PrepEdit edit,CancellationToken ct)
    {
        var src=await Allowed(id,ct);
        var dir=SaveDir(id);
        await using var gate=await ResearchStore.Lock(dir,".save.lock",ct);
        var current=await Saved(id,ct);
        var hash=LibraryObjects.Sha(Json.Write(edit));
        if (current?.RequestHash==hash && current.Revision==edit.Revision+1)
            return new {source=src.Info,current.Revision,document=current.Document};
        var doc=await Apply(src,current,edit,ct);
        var saved=new PrepSaved(edit.Revision+1,doc,Clock.Now,hash);
        await ResearchStore.Write(Path.Combine(dir,"copy.json"),saved,ct);
        return new {source=src.Info,saved.Revision,document=doc};
    }
    public async Task<object> Candidates(string id,PrepQuery query,CancellationToken ct)
    {
        var src=await Allowed(id,ct);
        var doc=await Apply(src,await Saved(id,ct),query.Edit,ct);
        var (module,row)=Target(doc,query.Target,query.Kind);
        Guard.That(query.Offset>=0 && query.Search is {Length:<=100},"筛选参数无效");
        var options=new List<PrepOption>();
        var skipped=0;
        var topics=(row?.Knowledge??[]).Append(module.Topic).Where(t=>t.Length>0).Distinct().ToArray();
        var relevant=(await Sources(ct)).Values.Where(s=>s.Info.Id!=id && s.Info.State=="ready" && SameSubject(src.Info.Subject,s.Info.Subject))
            .OrderBy(s=>s.Info.Id,StringComparer.Ordinal).ToArray();
        // Page by source to bound document parsing, including when a page has no matches.
        foreach(var other in relevant.Skip(query.Offset).Take(4)) {
            PrepDocument candidate;
            try { candidate=await Content(other,ct); }
            catch(Exception e) when(e is ApiException {Status:422} or FileNotFoundException or InvalidDataException) {
                skipped++; continue;
            }
            foreach(var m in candidate.Modules) {
                if(row==null && m.Origin!=module.Origin && m.Topic==module.Topic && m.Rows.Length>0)
                    options.Add(new(m.Origin,other.Info.Title,m,null));
                else if(row!=null) foreach(var q in m.Rows.Where(q=>q.Question && q.Origin!=row.Origin &&
                    (topics.Length==0 || topics.Intersect(q.Knowledge.Append(m.Topic)).Any())))
                    options.Add(new(q.Origin,other.Info.Title,null,q));
            }
        }
        var next=query.Offset+4<relevant.Length?query.Offset+4:(int?)null;
        if(row!=null) {
            var matches=(await Bank(ct)).Where(q=>q.Question.Id!=row.Origin.Part && SameSubject(src.Info.Subject,q.Question.Subject) &&
                (topics.Length==0 || topics.Intersect(q.KnowledgePoints).Any() || topics.Any(t=>q.Question.Text.Contains(t))) &&
                (query.Search.Length==0 || (q.Question.Text+string.Join(" ",q.KnowledgePoints)).Contains(query.Search))).ToArray();
            var bankOffset=(query.Offset/4)*12;
            foreach(var q in matches.Skip(bankOffset).Take(12)) options.Add(new(BankRow(q).Origin,q.Question.SourceTitle,null,BankRow(q)));
            if(bankOffset+12<matches.Length) next=query.Offset+4;
        }
        return new {skipped,items=options.Where(o=>query.Search.Length==0 || (o.Title+o.Module?.Title+o.Row?.Text).Contains(query.Search)),next};
    }
    public async Task<IResult> Media(PrepRef origin,int? page,CancellationToken ct)
    {
        Guard.That(page==null || page>0,"预览页码无效");
        var dir=ContentDir(origin.Source,origin.Version);
        var master=Path.Combine(dir,"source.docx");
        var itemDir=Path.Combine(dir,"preview-"+LibraryObjects.Sha(origin.Part));
        ContentBlock[] blocks;
        if(origin.Source=="bank") {
            var q=(await Bank(ct)).FirstOrDefault(q=>q.Question.Id==origin.Part)??throw Missing();
            if(q.Question.Revision!=origin.Version) throw Stale();
            master=Path.Combine(itemDir,"source.docx");
            await using var gate=await ResearchStore.Lock(itemDir,".source.lock",ct);
            var data=Path.Combine(itemDir,"blocks.json");
            if(!File.Exists(data)) {
                var paper=await bank.ResearchPaper(origin.Part,origin.Version,ct);
                await using (var input=await objects.Get(paper.SourceKey,ct))
                await using (var file=File.Create(master)) await input.CopyToAsync(file,ct);
                await ResearchStore.Write(data,Json.Read<ContentBlock[]>(paper.BlocksJson),ct);
            }
            blocks=await Read<ContentBlock[]>(data,ct);
        } else {
            var source=await Allowed(origin.Source,ct);
            // Serving an old cached revision is limited to previously readable content in this owner's directory.
            var manifest=Path.Combine(dir,"document.json");
            if(!File.Exists(manifest)) {if(origin.Version!=source.Info.Version) throw Stale(); await Content(source,ct);}
            var doc=await Read<PrepDocument>(manifest,ct);
            var part=doc.Modules.SelectMany(m=>m.Rows).SingleOrDefault(q=>q.Origin==origin && q.HasPreview)??throw Missing();
            if(part.Id=="original") {
                Guard.That(page==null || page==1,"页码无效");
                return page==null?Results.Ok(new {pages=1}):Results.File(Path.Combine(dir,"original"+Path.GetExtension(source.FileName).ToLowerInvariant()),TeacherOriginals.ContentType(Path.GetExtension(source.FileName).ToLowerInvariant()));
            }
            blocks=await Read<ContentBlock[]>(Path.Combine(dir,part.Id+".json"),ct);
        }
        var ready=Path.Combine(itemDir,"pages");
        if(!Directory.Exists(ready)) {
            await using var gate=await ResearchStore.Lock(itemDir,".render.lock",ct);
            if(!Directory.Exists(ready)) {
                var work=Path.Combine(itemDir,Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                try {
                    var (pages,_)=await words.RenderQuestionPreview(master,Guid.NewGuid(),null,blocks,work,ct);
                    var stage=Directory.CreateDirectory(Path.Combine(work,"pages")).FullName;
                    for(int i=0;i<pages.Length;i++) File.Move(pages[i],Path.Combine(stage,(i+1)+".png"));
                    Directory.Move(stage,ready);
                } finally {Directory.Delete(work,true);}
            }
        }
        if(page==null) return Results.Ok(new {pages=Directory.GetFiles(ready,"*.png").Length});
        var image=Path.Combine(ready,page+".png");
        if(!File.Exists(image)) throw Missing();
        return Results.File(image,"image/png");
    }
    public async Task<IResult> InlineMedia(PrepRef origin,string field,int index,CancellationToken ct) {
        var source=await Allowed(origin.Source,ct);
        if(source.Draft==null) throw Missing();
        var path=Path.Combine(ContentDir(origin.Source,origin.Version),"document.json");
        if(!File.Exists(path)) throw Missing();
        var row=(await Read<PrepDocument>(path,ct)).Modules.SelectMany(m=>m.Rows).FirstOrDefault(q=>q.Origin==origin)??throw Missing();
        var html=field switch {"stem"=>row.Text,"answer"=>row.Answer,"analysis"=>row.Analysis,_=>throw Missing()};
        var urls=ResearchMedia.Sources(html);
        if(index<0 || index>=urls.Length) throw Missing();
        var image=await ResearchMedia.Fetch(urls[index],clients,ct);
        return Results.File(image.Bytes,image.Type);
    }
    public async Task<IResult> Original(string id,CancellationToken ct)
    {
        var source=await Allowed(id,ct);
        var ext=Path.GetExtension(source.FileName).ToLowerInvariant();
        var type=TeacherOriginals.ContentType(ext);
        if(source.Draft is {} draft) {
            if(draft.FileName.Length==0) throw Missing();
            return Results.File(Path.Combine(store.Dir(draft.Owner,draft.Id),"original"+ext),type,draft.FileName);
        }
        return Results.File(await objects.Get(source.Key,ct),type,source.FileName);
    }
    public static void Map(RouteGroupBuilder api)
    {
        var prep=api.MapGroup("/prep").AddEndpointFilter(async (context,next)=>{
            context.HttpContext.Response.Headers.CacheControl="private, no-store";
            return await next(context);
        });
        prep.MapGet("/",(PrepWorkspace w,CancellationToken ct)=>w.Catalog(ct));
        prep.MapGet("/inline",(string source,string version,string part,string field,int index,PrepWorkspace w,CancellationToken ct)=>w.InlineMedia(new(source,version,part),field,index,ct));
        prep.MapGet("/media",(string source,string version,string part,int? page,PrepWorkspace w,CancellationToken ct)=>w.Media(new(source,version,part),page,ct));
        prep.MapGet("/{id}/original",(string id,PrepWorkspace w,CancellationToken ct)=>w.Original(id,ct));
        prep.MapGet("/{id}",(string id,PrepWorkspace w,CancellationToken ct)=>w.Open(id,ct));
        prep.MapPost("/{id}/preview",(string id,PrepEdit edit,PrepWorkspace w,CancellationToken ct)=>w.Preview(id,edit,ct));
        prep.MapPost("/{id}/candidates",(string id,PrepQuery query,PrepWorkspace w,CancellationToken ct)=>w.Candidates(id,query,ct));
        prep.MapPut("/{id}",(string id,PrepEdit edit,PrepWorkspace w,CancellationToken ct)=>w.Save(id,edit,ct));
    }
}
