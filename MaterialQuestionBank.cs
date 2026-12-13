using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
namespace Siyue;

public sealed record BankSelection(string Id,string Revision);
public sealed record MaterialPaperInput(string Title,string Lecture,string Date,BankSelection[] Questions,Guid RequestId,string[]? KnowledgePoints=null);
public sealed record MaterialPaperQuestion(string Id,string Revision,string Label,string Source,string SourceKey,string? SourceHash,string BlocksJson);
public sealed record MaterialPaperSnapshot(string Title,string Lecture,string Date,string RequestHash,MaterialPaperQuestion[] Questions,string[]? KnowledgePoints=null, bool StudentCopy=false, ModulePaperLayout? ModuleLayout=null);
public sealed record MaterialPaperResult(Guid Id, string State);
public sealed record MaterialBankEntry(string Id,string Revision,string Label,string Text,string Subject,string Grade,string[] Tags,string SourceId,string SourceTitle,string CourseName,string Lecture,string Kind,bool Shared,string OpenRoute);
// A live read index of reviewed source records: review, undo, edits and access revocation
// become effective immediately, with no duplicate import/OCR jobs or stale copied approvals.
public sealed partial class MaterialQuestionBank(Data db,LibraryEditDb library,Access access,IObjects objects,LibraryObjects blobs,Files files,LibraryWorkspaceStore workspace) {
    sealed record Item(MaterialBankEntry View,MaterialPaperQuestion Paper,string[] PreviewKeys,string? CanonicalId);
    static string Hash(string text)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    static readonly string[] Subjects=["数学","物理","化学","语文","英语","生物","历史","地理","政治","信息技术"];
    static readonly string[] Grades=["高三","高二","高一","初三","初二","初一","六年级","五年级","四年级","三年级","二年级","一年级"];
    static string Subject(string text)=>Subjects.FirstOrDefault(text.Contains)??"未标注";
    static string Grade(string text)=>Grades.FirstOrDefault(text.Contains)??"未标注";
    static string TextOf(string json)=>string.Join("\n",Json.Read<ContentBlock[]>(json).Select(b=>b.Text).Where(t=>!string.IsNullOrWhiteSpace(t)));
    async Task<List<Item>> Index(CancellationToken ct,Guid? handoutId=null,Guid? materialCourse=null,Guid? materialId=null) {
        var user=access.User;Guard.That(user.Role is "admin" or "teacher","需要教师账号",403);
        var output=new List<Item>();
        var hiddenSources = new HashSet<string>();
        var boundCourses = await TeacherLibraryAccess.BoundCourses(db, user.Id).ToHashSetAsync(ct);
        if(materialId==null) {
        // A module-detail request already requires access to the complete handout.
        var shared=handoutId==null?await PublishedCourseBooks.BankHandouts(db,ct):Array.Empty<Guid>();
        var visible = TeacherLibraryAccess.Handouts(db, user).Select(h => h.Id);
        var rows=await (from q in db.Questions.AsNoTracking() join h in db.Handouts.AsNoTracking() on q.HandoutId equals h.Id
            join l in db.Lectures.AsNoTracking() on h.LectureId equals l.Id join c in db.Courses.AsNoTracking() on l.CourseId equals c.Id
            where (handoutId==null||h.Id==handoutId) && q.Confirmed && (h.State=="draft"||h.State=="published") && h.Error==null && h.NormalizedKey!="" && !c.Retired &&
            (l.ClassId==null || db.Classes.Any(cl=>cl.Id==l.ClassId)) &&
            (shared.Contains(h.Id) || visible.Contains(h.Id))
            orderby c.Name,l.Sequence,q.Order,q.Id select new {Q=q,H=h,L=l,C=c, CanReadOriginal=visible.Contains(h.Id)}).ToArrayAsync(ct);
        foreach(var row in rows) {
            var q=row.Q;if(!PublishedCourseBooks.Reviewed(q)||!LibraryQuestionQuality.Assess(q.Family,q.Label,Json.Read<Issue[]>(q.IssuesJson),true).Replaceable)continue;
            var id="h:"+q.Id;var revision=Hash(Json.Write(new{QuestionRevision=q.Revision,q.BlocksJson,row.H.NormalizedKey,HandoutRevision=row.H.Revision}));
            if (!row.CanReadOriginal) hiddenSources.Add("h:"+row.H.Id);
            var lecture=$"第{row.L.Sequence}讲 · {row.L.Title}";var source=row.H.FileName+" · "+lecture+" · "+q.Label;
            output.Add(new(new(id,revision,q.Label,TextOf(q.BlocksJson),Subject(row.C.Name),Grade(row.C.Name),[],"h:"+row.H.Id,row.H.FileName,row.C.Name,lecture,"handout",shared.Contains(row.H.Id),shared.Contains(row.H.Id)?"#material-library?course="+row.C.Id:"#handout?id="+row.H.Id+"&courseId="+row.C.Id+(row.L.ClassId.HasValue?"&classId="+row.L.ClassId:"")),new(id,revision,q.Label,source,row.H.NormalizedKey,null,q.BlocksJson),Json.Read<string[]>(q.PreviewsJson),null));
        }
        }
        if(handoutId==null){
        var index=await CourseMaterials.ReadLibrary(objects,ct);var sharedCourses=index.Courses.Where(c=>c.SharedToTeachers && (materialCourse==null||c.CourseId==materialCourse.Value)).Select(c=>c.CourseId).ToArray();
        var courses=await db.Courses.AsNoTracking().Where(c=>sharedCourses.Contains(c.Id)&&!c.Retired).ToDictionaryAsync(c=>c.Id,ct);
        var materials=new Dictionary<Guid,CourseMaterial>();foreach(var course in courses.Keys)foreach(var m in (await CourseMaterials.Read(objects,course,ct,true)).Materials)if(materialId==null||m.Id==materialId)materials[m.Id]=m;
        var mids=materials.Keys.ToArray();var editions=(from h in library.Heads.AsNoTracking() join e in library.Editions.AsNoTracking() on h.CurrentEditionId equals e.Id where mids.Contains(h.MaterialId) orderby e.MaterialId select e).AsAsyncEnumerable();
        var canonicalQuery=library.Canonicals.AsNoTracking().Where(q=>q.ReviewState=="reviewed");
        if(materialId.HasValue){
            var current=await (from h in library.Heads.AsNoTracking() join e in library.Editions.AsNoTracking() on h.CurrentEditionId equals e.Id
                where h.MaterialId==materialId.Value select e.OccurrencesJson).SingleOrDefaultAsync(ct);
            var ids=current==null?[]:Json.Read<LibraryOccurrence[]>(current).Select(o=>o.CanonicalId).Distinct().ToArray();
            canonicalQuery=canonicalQuery.Where(q=>ids.Contains(q.Id));
        }
        var reviewed=await canonicalQuery.ToDictionaryAsync(q=>q.Id,ct);
        
        await foreach(var edition in editions.WithCancellation(ct))foreach(var o in LibraryEditing.Occurrences(edition).OrderBy(o=>o.Order)) {
            if(!o.Replaceable||!reviewed.TryGetValue(o.CanonicalId,out var q))continue;
            var m=materials[edition.MaterialId];
            if (user.Role != "admin" && !boundCourses.Contains(m.CourseId)) hiddenSources.Add("m:"+m.Id);
            var course=courses[m.CourseId];var subject=string.IsNullOrWhiteSpace(o.Subject)?Subject(course.Name):o.Subject;var grade=string.IsNullOrWhiteSpace(o.Grade)?Grade(course.Name):o.Grade;
            // Keep each source occurrence available so filtering a specific book never loses it.
            var id="c:"+edition.Id+":"+o.Id;var revision=Hash(edition.Id+":"+q.Id+":"+q.ReviewRevision+":"+o.BlocksSha256);
            var tags=(o.Tags??[]).Concat(Json.Read<string[]>(q.TagsJson)).Where(t=>!string.IsNullOrWhiteSpace(t)).Distinct().ToArray();
            output.Add(new(new(id,revision,o.Label,q.Text,subject,grade,tags,"m:"+m.Id,m.Title,course.Name,"", "material",true,"#material-edition?id="+m.Id+"&editionId="+edition.Id+"&questionId="+o.Id),new(id,revision,o.Label,m.Title+" · "+o.Label,"",null,""),[],q.Id));
        }
        }
        if(handoutId==null && materialId==null)foreach(var q in (await workspace.Custom(user.Id,ct)).Where(q=>q.Confirmed)) {
            var id="t:"+q.Id;var revision=Hash(Json.Write(q));
            output.Add(new(new(id,revision,"自供",q.Text,q.Tags.GetValueOrDefault("subject")?.FirstOrDefault()??"未标注",q.Tags.GetValueOrDefault("grade")?.FirstOrDefault()??"未标注",q.KnowledgePoints,id,"老师自供 · "+q.Source,"","","custom",false,"#question-bank"),new(id,revision,"自供",q.Source.Length>0?q.Source:"老师自供",q.SourceKey,q.SourceHash,q.BlocksJson),[],null));
        }
        // Question access never confers permission to open a complete source book.
        if (user.Role != "admin") {
            for (var i = 0; i < output.Count; i++) {
                var item = output[i];
                var view = item.View with { OpenRoute = "" };
                if (hiddenSources.Contains(view.SourceId)) {
                    view = view with { SourceId = "shared-bank", SourceTitle = "共享题库", CourseName = "", Lecture = "" };
                    item = item with { Paper = item.Paper with { Source = "共享题库 · " + view.Label } };
                }
                output[i] = item with { View = view };
            }
        }
        return output;
    }
    internal async Task<LibraryWorkspaceQuestion[]> EntriesForSource(Guid? handoutId,Guid? materialCourse,Guid? materialId,CancellationToken ct) =>
        (await Index(ct,handoutId,materialCourse,materialId)).Select(i=>new LibraryWorkspaceQuestion(i.View,[],i.View.Tags)).ToArray();
    public async Task<MaterialBankEntry[]> Entries(CancellationToken ct)=>(await Index(ct)).Select(i=>i.View).ToArray();
    public async Task<object> List(string? q,string? subject,string? grade,string? tag,string? source,string? scope,int page,CancellationToken ct) {
        q=(q??"").Trim();Guard.That(q.Length<=120&&page>=1&&page<=10000,"筛选参数无效");
        var all=(await Index(ct)).Select(i=>i.View).ToArray();var filtered=all.Where(x=>(string.IsNullOrEmpty(subject)||x.Subject==subject)&&(string.IsNullOrEmpty(grade)||x.Grade==grade)&&(string.IsNullOrEmpty(tag)||x.Tags.Contains(tag))&&(string.IsNullOrEmpty(source)||x.SourceId==source)&&(scope!="shared"||x.Shared)&&(scope!="mine"||!x.Shared)&&(q.Length==0||(x.Text+" "+x.SourceTitle+" "+x.CourseName+" "+x.Label+" "+string.Join(' ',x.Tags)).Contains(q,StringComparison.OrdinalIgnoreCase))).ToArray();
        return new {items=filtered.Skip((page-1)*24).Take(24),total=filtered.Length,page,pageSize=24,available=all.Length,
            subjects=all.Select(x=>x.Subject).Distinct().Order(),grades=all.Select(x=>x.Grade).Distinct().Order(),tags=all.SelectMany(x=>x.Tags).Distinct().Order(),sources=all.GroupBy(x=>x.SourceId).Select(g=>new{id=g.Key,name=g.First().SourceTitle,count=g.Count()}).OrderBy(x=>x.name)};
    }
    async Task<Item> Find(string id,CancellationToken ct)=>(await Index(ct)).SingleOrDefault(i=>i.View.Id==id)??throw new ApiException(404,"题目尚未校对、已更新或当前无权查看，请刷新题库");
    readonly Dictionary<string,(string Key,string Hash)> frozenContexts=new();
    async Task<MaterialPaperQuestion> Payload(Item item,CancellationToken ct) {
        if(item.CanonicalId==null){
            if(!frozenContexts.TryGetValue(item.Paper.SourceKey,out var stored)){
                await using var source=await objects.Get(item.Paper.SourceKey,ct);using var buffer=new MemoryStream();var bytes=new byte[65536];for(;;){var n=await source.ReadAsync(bytes,ct);if(n==0)break;Guard.That(buffer.Length+n<=128*1024*1024,"题目原稿过大，请拆分后生成",422);buffer.Write(bytes,0,n);}stored=await blobs.Put(buffer.ToArray(),".docx",WordDocuments.DocxType,ct);frozenContexts[item.Paper.SourceKey]=stored;
            }
            return item.Paper with {SourceKey=stored.Key,SourceHash=stored.Hash};
        }
        var q=await library.Canonicals.AsNoTracking().SingleAsync(q=>q.Id==item.CanonicalId,ct);Guard.That(q.ReviewState=="reviewed","题目校对状态已变化",409);
        var payload=await blobs.Payload(q,ct);
        return item.Paper with {SourceKey=payload.ContextDocxKey,SourceHash=payload.ContextDocxSha256,BlocksJson=Json.Write(payload.Blocks.Select(xml=>new ContentBlock(xml,"","paragraph")))};
    }
    internal async Task<MaterialPaperQuestion> ResearchPaper(string id, string revision, CancellationToken ct) {
        var item = await Find(id, ct);
        Guard.That(item.View.Revision == revision, "题目已更新，请重新选择", 409);
        return await Payload(item, ct);
    }
    public async Task<object> Detail(string id,CancellationToken ct) {
        var item=await Find(id,ct);var images=new List<string>();
        foreach(var key in item.PreviewKeys)images.Add(await files.Grant(key,"image/png","题目预览",staffId:access.User.Id));
        if(item.CanonicalId!=null){var q=await library.Canonicals.AsNoTracking().SingleAsync(q=>q.Id==item.CanonicalId,ct);var p=await blobs.Payload(q,ct);foreach(var a in p.Blocks.SelectMany(WordDocuments.ImageReferences).Distinct().Select(r=>p.Assets[r])){await blobs.Read(a.ObjectKey,a.Sha256,ct,16*1024*1024);images.Add(await files.Grant(a.ObjectKey,a.ContentType,"题目原图",staffId:access.User.Id));}}
        if(item.View.Kind=="custom") {var own=(await workspace.Custom(access.User.Id,ct)).Single(q=>"t:"+q.Id==item.View.Id);if(own.ImageKey!=null)images.Add(await files.Grant(own.ImageKey,own.ImageMime!,"自供题原图",staffId:access.User.Id));}
        return new{question=item.View,images};
    }
    public Task<MaterialPaperResult> Create(MaterialPaperInput input, CancellationToken ct) => Create(input, null, null, ct);

    internal Task<MaterialPaperResult> CreateForStudent(MaterialPaperInput input, Student student, Guid course, CancellationToken ct) =>
        Create(input, student, course, ct);

    async Task<MaterialPaperResult> Create(MaterialPaperInput input, Student? student, Guid? course, CancellationToken ct) {
        var title=Guard.Name(input.Title);Guard.That(input.Lecture.Length<=80&&input.Questions.Length is >0 and <=50&&input.Questions.Select(q=>q.Id).Distinct().Count()==input.Questions.Length&&input.RequestId!=Guid.Empty,"请选择1至50道不重复的题目");
        Guard.That(DateOnly.TryParseExact(input.Date,"yyyy-MM-dd",out _),"日期无效");
        Guard.That(input.KnowledgePoints==null||input.KnowledgePoints.Length==input.Questions.Length&&input.KnowledgePoints.All(k=>k.Length is >0 and <=80),"知识点与题目数量不一致");
        var hash=input.KnowledgePoints==null?Hash(Json.Write(new{Title=title,input.Lecture,input.Date,input.Questions})):Hash(Json.Write(new{Title=title,input.Lecture,input.Date,input.Questions,input.KnowledgePoints}));var id=new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("material-paper:"+access.User.Id+":"+input.RequestId))[..16]);
        if (student != null) {
            await access.Class(student.ClassId, course);
            hash = Hash(Json.Write(new { Standard = hash, StudentId = student.Id, student.ClassId, CourseId = course }));
        }
        var existing=await db.Documents.SingleOrDefaultAsync(d=>d.Id==id,ct);
        if(existing!=null){Guard.That(existing.StaffId==access.User.Id&&existing.Kind=="question-paper"&&Json.Read<MaterialPaperSnapshot>(existing.SnapshotJson).RequestHash==hash,"请求已提交，请勿改变已提交的选题",409);return new(existing.Id, existing.State);}
        Guard.That(await db.Documents.CountAsync(d=>d.StaffId==access.User.Id&&d.Kind=="question-paper"&&(d.State=="queued"||d.State=="processing"),ct)<3,"正在生成的讲义较多，请等待完成",429);
        var index=(await Index(ct)).ToDictionary(i=>i.View.Id);var picked=new List<MaterialPaperQuestion>();
        foreach(var selection in input.Questions){Guard.That(index.TryGetValue(selection.Id,out var item),"所选题目已更新或不可见，请刷新后重新选择",409);Guard.That(item!.View.Revision==selection.Revision,"所选题目已变更，请重新选择",409);picked.Add(await Payload(item,ct));}
        var latest=(await Index(ct)).ToDictionary(i=>i.View.Id,i=>i.View.Revision);
        Guard.That(input.Questions.All(q=>latest.GetValueOrDefault(q.Id)==q.Revision),"选题期间原题已变化，请刷新重选",409);
        var snapshot=Json.Write(new MaterialPaperSnapshot(title,input.Lecture,input.Date,hash,picked.ToArray(),input.KnowledgePoints,StudentCopy:student != null));Guard.That(Encoding.UTF8.GetByteCount(snapshot)<=8*1024*1024,"所选题目内容较大，请分批生成");
        var doc=new ExportDocument{Id=id,BatchId=id,StaffId=access.User.Id,Kind="question-paper",Layout="question-paper",ClassId=student?.ClassId,CourseId=course,StudentId=student?.Id,StudentName=title,SourceFileName=title+".docx",SnapshotJson=snapshot,TemplateVersion="material-paper-v1"};db.Documents.Add(doc);db.Work.Add(new WorkItem{Id=id,Kind="question-paper",EntityId=id});db.Audits.Add(new Audit{StaffId=access.User.Id,Action="material-bank.paper.create",TargetId=id});
        try{await db.SaveChangesAsync(ct);}catch(DbUpdateException){db.ChangeTracker.Clear();var saved=await db.Documents.SingleOrDefaultAsync(d=>d.Id==id,ct);if(saved==null||saved.StaffId!=access.User.Id||Json.Read<MaterialPaperSnapshot>(saved.SnapshotJson).RequestHash!=hash)throw;return new(saved.Id, saved.State);}
        return new(doc.Id, doc.State);
    }
    public static void Map(WebApplication app) {
        app.MapGet("/api/material-question-bank",(string? q,string? subject,string? grade,string? tag,string? source,string? scope,int? page,MaterialQuestionBank bank,CancellationToken ct)=>bank.List(q,subject,grade,tag,source,scope,page??1,ct));
        app.MapGet("/api/material-question-bank/question",(string id,MaterialQuestionBank bank,CancellationToken ct)=>bank.Detail(id,ct));
        app.MapPost("/api/material-question-bank/papers",(MaterialPaperInput input,MaterialQuestionBank bank,CancellationToken ct)=>bank.Create(input,ct));
        app.MapGet("/api/material-question-bank/papers",async(Data db,Access access,CancellationToken ct)=>await db.Documents.AsNoTracking().Where(d=>d.Kind=="question-paper"&&d.StaffId==access.User.Id).OrderByDescending(d=>d.CreatedAt).Take(30).Select(d=>new{d.Id,title=d.StudentName,d.State,d.Error,d.CreatedAt}).ToArrayAsync(ct));
        app.MapPost("/api/material-question-bank/papers/{id:guid}/retry",async(Guid id,Data db,Access access,CancellationToken ct)=>{
            var doc=await access.Document(id);Guard.That(doc.Kind=="question-paper","讲义不存在",404);if(doc.State!="failed")return Results.Ok(new{doc.Id,doc.State});
            Guard.That(await db.Documents.CountAsync(d=>d.StaffId==doc.StaffId&&d.Kind=="question-paper"&&(d.State=="queued"||d.State=="processing"),ct)<3,"请等待当前讲义生成完成",429);
            await using var tx=await db.Database.BeginTransactionAsync(ct);var changed=await db.Documents.Where(d=>d.Id==id&&d.State=="failed").ExecuteUpdateAsync(s=>s.SetProperty(d=>d.State,"queued").SetProperty(d=>d.Error,(string?)null),ct);
            if(changed==1){var count=await db.Work.Where(w=>w.Id==id&&w.Kind=="question-paper"&&w.State=="failed").ExecuteUpdateAsync(s=>s.SetProperty(w=>w.State,"queued").SetProperty(w=>w.Error,(string?)null).SetProperty(w=>w.LeaseUntil,(DateTimeOffset?)null),ct);Guard.That(count==1,"任务状态已变更，请刷新",409);db.Audits.Add(new Audit{StaffId=access.User.Id,Action="material-bank.paper.retry",TargetId=id});await db.SaveChangesAsync(ct);}await tx.CommitAsync(ct);return Results.Ok(new{id,state="queued"});
        });
        app.MapGet("/api/material-question-bank/papers/{id:guid}",async(Guid id,Data db,Access access,CancellationToken ct)=>{var d=await access.Document(id);Guard.That(d.Kind=="question-paper","讲义不存在",404);return new{d.Id,title=d.StudentName,d.State,d.Error,d.CreatedAt};});
    }
}
