using Microsoft.EntityFrameworkCore;
namespace Siyue;

public sealed record ResearchProblem(Guid Id,string Kind,string Category,string Title,string FileName,Guid CourseId,string CourseName,
    Guid? ClassId,string? ClassName,Guid? UploaderId,string UploaderName,string State,int ProblemCount,string[] Reasons,
    int QuestionCount,int BlockingQuestionCount,int UnconfirmedQuestionCount,Guid[] HandoutIds,Guid? LectureId,Guid? MaterialId,
    string Route,Dictionary<string,string> RouteParameters,string SourceRoute);
public sealed record ResearchWorkbenchCourse(Guid Id,string Name,bool CanManage,int BookCount,int LectureCount,int HandoutCount,int PendingCount,int ProblemCount,int DraftCount,int PublishedCount);
public sealed record ResearchWorkbenchSnapshot(ResearchProblem[] Problems,ResearchWorkbenchCourse[] Courses,int Pending);

public static class CentralResearchWorkbench
{
    public static async Task<bool> Allowed(Data db,Access access,CancellationToken ct) =>
        await db.Staff.AnyAsync(s=>s.Id==access.User.Id&&s.Enabled&&s.Role=="admin",ct);
    public static async Task Require(Data db,Access access,CancellationToken ct) => Guard.That(await Allowed(db,access,ct),"全库教研资料需要管理员权限",403);
    static T[] Read<T>(string json) {try{return Json.Read<T[]>(json);}catch(System.Text.Json.JsonException){return [];}}
    static bool Waiting(string state)=>state is "awaiting-approval" or "rejected" or "library-reused";
    static bool Broken(Question q) {try{return Json.Read<Issue[]>(q.IssuesJson).Any(i=>i.Blocking)||!WordDocuments.ReadableBlocks(q);}catch{return true;}}
    static bool Unreviewed(Question q) {try{return !q.Confirmed||Json.Read<string[]>(q.PreviewsJson).Length==0;}catch{return true;}}

    sealed record OccurrenceStatus(Guid Id, string CanonicalId, bool Replaceable);
    sealed record EditionStatus(Guid Id, Guid ActorStaffId, string ActorName, OccurrenceStatus[] Occurrences);
    struct QuestionCounts
    {
        public int Total, Blocking, Unconfirmed, Problems;
    }

    static readonly SemaphoreSlim SnapshotGate = new(1);
    static async Task<ResearchWorkbenchSnapshot> Snapshot(Data db, LibraryEditDb library, IObjects objects, CancellationToken ct)
    {
        await SnapshotGate.WaitAsync(ct);
        try { return await BuildSnapshot(db, library, objects, ct); }
        finally { SnapshotGate.Release(); }
    }

    static async Task<ResearchWorkbenchSnapshot> BuildSnapshot(Data db,LibraryEditDb library,IObjects objects,CancellationToken ct)
    {
        // Read material metadata only. No student, attendance or grading table participates.
        var courses=await db.Courses.AsNoTracking().Where(c=>!c.Retired).OrderBy(c=>c.Name).ToArrayAsync(ct); var courseMap=courses.ToDictionary(c=>c.Id);
        var classes=await db.Classes.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(c=>c.Id,c=>c.Name,ct);
        var staff=await db.Staff.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(s=>s.Id,s=>s.Name,ct);
        var books=await db.BookImports.AsNoTracking().Where(b=>courseMap.Keys.Contains(b.CourseId)).ToArrayAsync(ct);
        var lectures=await db.Lectures.AsNoTracking().Where(l=>courseMap.Keys.Contains(l.CourseId)).ToArrayAsync(ct);var lectureMap=lectures.ToDictionary(l=>l.Id);
        var handouts=await db.Handouts.AsNoTracking().Where(h=>lectureMap.Keys.Contains(h.LectureId)).ToArrayAsync(ct); var handoutMap=handouts.ToDictionary(h=>h.Id);
        var counts = new Dictionary<Guid, QuestionCounts>();
        var questions = db.Questions.AsNoTracking().Where(q => handoutMap.Keys.Contains(q.HandoutId));
        await foreach (var q in questions.AsAsyncEnumerable().WithCancellation(ct))
        {
            var group = counts.GetValueOrDefault(q.HandoutId);
            var broken = Broken(q);
            var unconfirmed = Unreviewed(q);
            group.Total++;
            if (broken) group.Blocking++;
            if (unconfirmed) group.Unconfirmed++;
            if (broken || unconfirmed) group.Problems++;
            counts[q.HandoutId] = group;
        }
        var submissions=await db.ReviewSubmissions.AsNoTracking().Select(s=>new {s.Kind,s.TargetId,s.State,s.UploaderId}).ToArrayAsync(ct);var submit=submissions.ToDictionary(s=>(s.Kind,s.TargetId));
        var uploads=await db.Audits.AsNoTracking().Where(a=>a.Action=="handout.upload").Select(a=>new {a.TargetId,a.StaffId}).ToArrayAsync(ct);
        var owned=new HashSet<Guid>();var result=new List<ResearchProblem>();
        void Add(Guid id,string kind,string state,string file,Guid courseId,Guid? classId,Guid? owner,Handout[] children,string? error,Guid? lectureId=null,int missingChildren=0) {
            if(Waiting(state)||submit.TryGetValue((kind,id),out var review)&&review.State is "pending" or "rejected" or "reused")return;
            var groups=children.Select(h=>counts.GetValueOrDefault(h.Id)).ToArray();var blocking=groups.Sum(g=>g.Blocking);var unconfirmed=groups.Sum(g=>g.Unconfirmed);
            var failed=(kind=="book"&&state=="failed"?1:0)+children.Count(h=>h.State=="failed");var split=kind=="book"&&state=="review";
            var drafts=children.Count(h=>h.State=="draft");var empty=children.Count(h=>h.State is "draft" or "published"&&!counts.ContainsKey(h.Id));
            var reasons=new List<string>();if(failed>0)reasons.Add($"{failed}项解析或预览失败"+(string.IsNullOrWhiteSpace(error)?"":"："+error));
            if(split)reasons.Add("原稿已就绪，等待确认讲次划分");if(blocking>0)reasons.Add($"{blocking}道题存在阻断问题或正文缺失");
            if(unconfirmed>0)reasons.Add($"{unconfirmed}道题尚未完成校对或缺少预览");if(empty>0)reasons.Add($"{empty}讲尚无可校对题目");
            if(missingChildren>0)reasons.Add($"{missingChildren}讲缺失讲义或讲次关联不一致");
            if(drafts>0)reasons.Add($"{drafts}讲尚未发布");
            var category=failed>0?"failed":split?"split-review":blocking>0||empty>0||missingChildren>0?"question-issues":drafts>0||unconfirmed>0?"review":null;
            if(category==null)return;
            var count=failed+(split?1:0)+groups.Sum(g=>g.Problems)+empty+missingChildren;if(count==0)count=drafts;
            result.Add(new(id,kind,category,Path.GetFileNameWithoutExtension(file),file,courseId,courseMap.GetValueOrDefault(courseId)?.Name??"课程记录缺失",classId,classId.HasValue?classes.GetValueOrDefault(classId.Value):null,owner,owner.HasValue?staff.GetValueOrDefault(owner.Value)??"来源教师记录缺失":"历史导入",state,count,reasons.ToArray(),groups.Sum(g=>g.Total),blocking,unconfirmed,children.Select(h=>h.Id).ToArray(),lectureId,null,kind,new(){{"id",id.ToString()},{"central","1"}},$"/central-research/sources/{kind}/{id}"));
        }
        foreach(var b in books) {
            var ids=Read<BookSection>(b.SectionsJson).Where(s=>s.Kind=="lesson"&&s.HandoutId.HasValue).Select(s=>s.HandoutId!.Value).Distinct().ToArray();
            var children=ids.Where(handoutMap.ContainsKey).Select(id=>handoutMap[id]).Where(h=>lectureMap[h.LectureId].CourseId==b.CourseId&&lectureMap[h.LectureId].ClassId==b.ClassId).ToArray();
            owned.UnionWith(children.Select(h=>h.Id));Add(b.Id,"book",b.State,b.FileName,b.CourseId,b.ClassId,b.StaffId,children,b.Error,missingChildren:b.State=="split"?Math.Max(1,Read<BookSection>(b.SectionsJson).Count(s=>s.Kind=="lesson"))-children.Length:0);
        }
        foreach(var h in handouts.Where(h=>!owned.Contains(h.Id))) {var l=lectureMap[h.LectureId];var owner=submit.GetValueOrDefault(("handout",h.Id))?.UploaderId??uploads.FirstOrDefault(a=>a.TargetId==h.Id)?.StaffId;Add(h.Id,"handout",h.State,h.FileName,l.CourseId,l.ClassId,owner,[h],h.Error,l.Id);}
        var index=await CourseMaterials.ReadLibrary(objects,ct);
        var heads=await library.Heads.AsNoTracking().ToDictionaryAsync(h=>h.MaterialId,ct);
        var editionIds=heads.Values.Where(h=>h.CurrentEditionId.HasValue).Select(h=>h.CurrentEditionId!.Value).ToArray();
        var editions = new Dictionary<Guid, EditionStatus>();
        var currentEditions = library.Editions.AsNoTracking().Where(e => editionIds.Contains(e.Id))
            .Select(e => new { e.Id, e.ActorStaffId, e.ActorName, e.OccurrencesJson });
        await foreach (var edition in currentEditions.AsAsyncEnumerable().WithCancellation(ct))
        {
            var occurrences = Read<OccurrenceStatus>(edition.OccurrencesJson);
            editions.Add(edition.Id, new(edition.Id, edition.ActorStaffId, edition.ActorName, occurrences));
        }
        var canonicalIds = editions.Values.SelectMany(e => e.Occurrences).Select(o => o.CanonicalId).Distinct().ToArray();
        var canonicals = await library.Canonicals.AsNoTracking().Where(q => canonicalIds.Contains(q.Id))
            .Select(q => new { q.Id, q.ReviewState, HasContent = q.Text != "" || q.PayloadKey != "" })
            .ToDictionaryAsync(q => q.Id, ct);
        foreach(var entry in index.Courses.Where(c=>c.SharedToTeachers&&courseMap.ContainsKey(c.CourseId))) {
            var manifest=await CourseMaterials.Read(objects,entry.CourseId,ct,true);
            // Companion originals and superseded versions belong to their explicitly linked primary.
            var superseded=manifest.Materials.Where(m=>m.PreviousMaterialId.HasValue).Select(m=>m.PreviousMaterialId!.Value).ToHashSet();
            foreach(var m in manifest.Materials.Where(m=>m.CompanionOfMaterialId==null&&!superseded.Contains(m.Id))) {
                heads.TryGetValue(m.Id,out var head);var edition=head?.CurrentEditionId is Guid eid?editions.GetValueOrDefault(eid):null;
                var occurrences=edition?.Occurrences ?? [];
                var boundary=occurrences.Count(o=>!o.Replaceable);var pending=occurrences.Count(o=>!canonicals.TryGetValue(o.CanonicalId,out var q)||q.ReviewState!="reviewed");
                var valid=lectures.Where(l=>l.CourseId==m.CourseId&&l.ClassId==null&&m.LectureIds.Contains(l.Id)).ToArray();var sections=CourseMaterialSectionIndex.Read(m,valid);
                var reasons=new List<string>();var incomplete=0;
                if(m.LectureIds.Length==0&&m.Role is "handout" or "practice"){incomplete++;reasons.Add("原稿已收录，尚未建立讲次");}
                else if(valid.Length!=m.LectureIds.Length){incomplete++;reasons.Add("讲次关联缺失或不属于当前共享课程");}
                if(valid.Length>0) {
                    var pdfSource=edition==null||edition.Id==sections.SourceEditionId;
                    var unavailable=sections.Lectures.Count(s=>!(pdfSource&&s.StartPage.HasValue&&s.EndPage.HasValue)&&!(s.QuestionIds.Length>0&&s.QuestionIds.All(id=>occurrences.Any(o=>o.Id==id&&canonicals.TryGetValue(o.CanonicalId,out var q)&&q.HasContent))));
                    if(unavailable>0){incomplete+=unavailable;reasons.Add($"{unavailable}讲缺少真实分讲预览或题目数据");}
                }
                if(boundary>0)reasons.Add($"{boundary}道题的正文边界待核对");if(pending>0)reasons.Add($"{pending}道题的内容尚未校对");
                if(reasons.Count==0)continue;
                var category=incomplete>0?"incomplete-material":boundary>0?"question-issues":"review";
                var route=edition==null?"material-library":"material-edition";var parameters=edition==null?new Dictionary<string,string>{{"course",m.CourseId.ToString()},{"book",m.Id.ToString()},{"central","1"}}:new Dictionary<string,string>{{"id",m.Id.ToString()},{"editionId",edition.Id.ToString()},{"central","1"}};
                result.Add(new(m.Id,"material",category,m.Title,m.FileName,m.CourseId,courseMap[m.CourseId].Name,null,null,edition?.ActorStaffId,edition?.ActorName??"共享资料导入",incomplete>0?"incomplete":boundary>0?"boundary-review":"review",incomplete+occurrences.Count(o=>!o.Replaceable||!canonicals.TryGetValue(o.CanonicalId,out var q)||q.ReviewState!="reviewed"),reasons.ToArray(),occurrences.Length,boundary,pending,[],null,m.Id,route,parameters,$"/central-research/sources/material/{m.Id}?courseId={m.CourseId}"));
            }
        }
        var rows=result.OrderBy(p=>Array.IndexOf(new[]{"failed","split-review","question-issues","review","incomplete-material"},p.Category)).ThenBy(p=>p.CourseName).ThenBy(p=>p.Title).ThenBy(p=>p.Id).ToArray();
        var stats=courses.Where(c=>!c.Retired&&c.Id!=new Guid("1740d5dc-1a24-4852-b31b-dc58a9d1d32a")&&c.Name!="班级讲义").Select(c=> {var ls=lectures.Where(l=>l.CourseId==c.Id).Select(l=>l.Id).ToHashSet();var hs=handouts.Where(h=>ls.Contains(h.LectureId)).ToArray();var bs=books.Where(b=>b.CourseId==c.Id).ToArray();var targets=hs.Select(h=>h.Id).Concat(bs.Select(b=>b.Id)).ToHashSet();return new ResearchWorkbenchCourse(c.Id,c.Name,true,bs.Length,ls.Count,hs.Length,submissions.Count(s=>s.State=="pending"&&targets.Contains(s.TargetId)),rows.Count(p=>p.CourseId==c.Id),hs.Count(h=>h.State=="draft"),hs.Count(h=>h.State=="published"));}).ToArray();
        return new(rows,stats,submissions.Count(s=>s.State=="pending"));
    }

    static object Dashboard(ResearchWorkbenchSnapshot s)
    {
        int Count(string category)=>s.Problems.Count(p=>p.Category==category);
        return new {pending=s.Pending,failed=Count("failed"),splitReview=Count("split-review"),questionIssues=Count("question-issues"),review=Count("review"),incompleteMaterial=Count("incomplete-material"),problemTotal=s.Problems.Length,courses=s.Courses.Length};
    }

    public static void MapCentralResearchWorkbench(this WebApplication app)
    {
        app.MapGet("/api/central-research/dashboard",async(Data db,Access access,LibraryEditDb library,IObjects objects,CancellationToken ct)=> {
            await Require(db,access,ct);var s=await Snapshot(db,library,objects,ct);return Dashboard(s);
        });
        app.MapGet("/api/central-research/problems",async(string? category,int? page,int? pageSize,Data db,Access access,LibraryEditDb library,IObjects objects,CancellationToken ct)=> {
            await Require(db,access,ct);var filter=category switch {null or "all"=>"all","draft"=>"review","incomplete-library"=>"incomplete-material",_=>category};
            Guard.That(new[]{"all","failed","split-review","question-issues","review","incomplete-material"}.Contains(filter),"问题分类无效");
            var s=await Snapshot(db,library,objects,ct);var rows=s.Problems.Where(p=>filter=="all"||p.Category==filter).ToArray();var index=Math.Clamp(page??0,0,100000);var size=Math.Clamp(pageSize??30,1,100);
            return new {items=rows.Skip(index*size).Take(size),total=rows.Length,page=index,pageSize=size,dashboard=Dashboard(s)};
        });
        app.MapGet("/api/central-research/courses",async(Data db,Access access,LibraryEditDb library,IObjects objects,CancellationToken ct)=> {await Require(db,access,ct);var snapshot=await Snapshot(db,library,objects,ct);return new {courses=snapshot.Courses,dashboard=Dashboard(snapshot)};});
        app.MapGet("/api/central-research/sources/{kind}/{id:guid}",async(string kind,Guid id,Guid? courseId,Data db,Access access,IObjects objects,Files files,CancellationToken ct)=> {
            await Require(db,access,ct);string key,name;
            if(kind=="book"){var b=await db.BookImports.AsNoTracking().SingleOrDefaultAsync(b=>b.Id==id,ct)??throw new ApiException(404,"原稿不存在");key=b.OriginalKey;name=b.FileName;}
            else if(kind=="handout"){var h=await db.Handouts.AsNoTracking().SingleOrDefaultAsync(h=>h.Id==id,ct)??throw new ApiException(404,"原稿不存在");key=h.OriginalKey;name=h.FileName;}
            else {Guard.That(kind=="material"&&courseId.HasValue,"资料类型无效");var index=await CourseMaterials.ReadLibrary(objects,ct);Guard.That(index.Courses.Any(c=>c.CourseId==courseId&&c.SharedToTeachers),"共享资料不存在",404);var m=(await CourseMaterials.Read(objects,courseId!.Value,ct,true)).Materials.SingleOrDefault(m=>m.Id==id)??throw new ApiException(404,"原稿不存在");key=m.ObjectKey;name=m.FileName;}
            Guard.That(key.Length>0&&await SharedHandoutMatches.Exists(objects,key,ct),"原稿文件缺失，请核对存储",409);var format=Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            return new {url=await files.Grant(key,format=="pdf"?"application/pdf":format=="docx"?WordDocuments.DocxType:"application/octet-stream",name,staffId:access.User.Id),fileName=name,format};
        });
        app.MapCentralMaterialReview();
    }
}
