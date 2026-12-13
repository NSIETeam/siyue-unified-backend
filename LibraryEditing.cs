using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
namespace Siyue;

public sealed record LibraryReplacementRequest(int Revision,string CandidateId,Guid RequestId);
public sealed record LibraryRecommendation(string CandidateId,string Text,string Subject,string Stage,string Grade,string[] Tags,double Score,string[] Reasons,string Source,bool Replaceable,string? UnavailableReason=null);
public sealed record LibraryRecommendationResult(string Status,string Message,LibraryRecommendation[] Matches);

public sealed class LibraryEditing(LibraryEditDb db, Data main, Access access,IObjects objects,LibraryObjects blobs,ILibraryEditionRenderer renderer,ILibraryBankRecommendations bank) {
    public async Task<CourseMaterial> Authorize(Guid materialId,CancellationToken ct) {
        var u=access.User;
        Guard.That(u.Role is "teacher" or "admin" && await main.Staff.AnyAsync(x=>x.Id==u.Id && x.Enabled && (x.Role=="teacher" || x.Role=="admin"),ct),"需要启用的教师或管理员账号",403);
        var index=await CourseMaterials.ReadLibrary(objects,ct);
        var head=await db.Heads.AsNoTracking().SingleOrDefaultAsync(x=>x.MaterialId==materialId,ct);
        foreach(var entry in index.Courses.Where(x=>x.SharedToTeachers && (head==null || x.CourseId==head.CourseId))) {
            Guard.That(await main.Courses.AnyAsync(x=>x.Id==entry.CourseId,ct),"共享课程不存在",409);
            var manifest=await CourseMaterials.Read(objects,entry.CourseId,ct,true);
            var material=manifest.Materials.SingleOrDefault(x=>x.Id==materialId); if(material!=null) { await TeacherLibraryAccess.RequireCourse(main,access,material.CourseId,ct); return material; }
        }
        throw new ApiException(404,"共享教材不存在或尚未开放");
    }
    public async Task<LibraryEdition> Edition(Guid id,CancellationToken ct) {
        var edition=await db.Editions.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct) ?? throw new ApiException(404,"教材版本不存在");
        await Authorize(edition.MaterialId,ct); return edition;
    }
    public static LibraryOccurrence[] Occurrences(LibraryEdition edition)=>Json.Read<LibraryOccurrence[]>(edition.OccurrencesJson);
    public static LibraryCanonicalQuestion InContext(LibraryCanonicalQuestion q,LibraryOccurrence o)=>WithContext(q,o.Subject,o.Stage,o.Grade,o.Tags??[]);
    public static LibraryCanonicalQuestion WithContext(LibraryCanonicalQuestion q,string subject,string stage,string grade,string[] tags)=>new(){Id=q.Id,PayloadKey=q.PayloadKey,PayloadSha256=q.PayloadSha256,Text=q.Text,Subject=subject,Stage=stage,Grade=grade,TagsJson=Json.Write(tags),ReviewState=q.ReviewState,EvidenceJson=q.EvidenceJson,CreatedAt=q.CreatedAt,ReviewRevision=q.ReviewRevision,ReviewedBy=q.ReviewedBy,ReviewedAt=q.ReviewedAt,ReviewEvidenceJson=q.ReviewEvidenceJson};
    public async Task<object> Summary(Guid materialId,CancellationToken ct) {
        await Authorize(materialId,ct); var head=await db.Heads.AsNoTracking().SingleOrDefaultAsync(x=>x.MaterialId==materialId,ct);
        var history=await db.Editions.AsNoTracking().Where(x=>x.MaterialId==materialId).OrderByDescending(x=>x.Number).Select(x=>new {x.Id,x.Number,x.CreatedAt,actor=x.ActorName,docxReady=x.DocxKey!="",pdfReady=x.PdfKey!=""}).ToArrayAsync(ct);
        return new {materialId,currentEditionId=head?.CurrentEditionId,revision=head?.Revision??0,history,canEdit=true};
    }
    public async Task<object> Detail(Guid id,Files files,CancellationToken ct) {
        var edition=await Edition(id,ct); var head=await db.Heads.AsNoTracking().SingleAsync(x=>x.MaterialId==edition.MaterialId,ct); var questions=new List<object>();
        var all=Occurrences(edition);var canonicalIds=all.Select(o=>o.CanonicalId).Distinct().ToArray();var canonicalRows=await db.Canonicals.AsNoTracking().Where(q=>canonicalIds.Contains(q.Id)).ToDictionaryAsync(q=>q.Id,ct);
        foreach(var o in all.OrderBy(x=>x.Order)) {
            var original=canonicalRows.GetValueOrDefault(o.CanonicalId)??throw new ApiException(409,"教材题目正文缺失，请核对来源");var q=InContext(original,o);
            questions.Add(new {o.Id,o.Order,o.Label,canonicalQuestionId=o.CanonicalId,q.Text,q.Subject,q.Stage,q.Grade,tags=Json.Read<string[]>(q.TagsJson),o.Replaceable,o.Reasons,boundaryCanConfirm=!all.Any(other=>other.Id!=o.Id&&Math.Max(other.RangeStart,o.RangeStart)<Math.Min(other.RangeEnd,o.RangeEnd)),reviewState=q.ReviewState,reviewRevision=q.ReviewRevision,source=Json.Read<System.Text.Json.JsonElement>(o.SourceJson)});
        }
        return new {edition.Id,edition.MaterialId,edition.Number,edition.Title,edition.CreatedAt,actor=edition.ActorName,revision=head.Revision,isCurrent=head.CurrentEditionId==id,canCentralReview=head.CurrentEditionId==id&&await CentralResearchWorkbench.Allowed(main,access,ct),docxReady=edition.DocxKey!="",pdfReady=edition.PdfKey!="",questions};
    }
    public async Task<object> QuestionImages(Guid id,Guid occurrenceId,Files files,CancellationToken ct) {
        var edition=await Edition(id,ct); var material=await Authorize(edition.MaterialId,ct); var o=Occurrences(edition).SingleOrDefault(x=>x.Id==occurrenceId)??throw new ApiException(404,"题目位置不存在");
        var q=await db.Canonicals.AsNoTracking().SingleAsync(x=>x.Id==o.CanonicalId,ct); var payload=await blobs.Payload(q,ct); var images=new List<object>();
        foreach(var asset in payload.Blocks.SelectMany(WordDocuments.ImageReferences).Select(r=>payload.Assets[r])) {
            await blobs.Read(asset.ObjectKey,asset.Sha256,ct,16*1024*1024);
            images.Add(new {sha256=asset.Sha256,url=await files.Grant(asset.ObjectKey,asset.ContentType,"题目原图",staffId:access.User.Id,courseId:material.CourseId)});
        }
        return new {images};
    }
    public async Task<LibraryCanonicalQuestion[]> SharedCandidates(CancellationToken ct) {
        var index=await CourseMaterials.ReadLibrary(objects,ct); var courseIds=index.Courses.Where(x=>x.SharedToTeachers).Select(x=>x.CourseId).ToArray();
        var active=await main.Courses.AsNoTracking().Where(x=>courseIds.Contains(x.Id)).Select(x=>x.Id).ToArrayAsync(ct);var allowed=new List<Guid>();
        foreach(var courseId in active) {var manifest=await CourseMaterials.Read(objects,courseId,ct,true);allowed.AddRange(manifest.Materials.Select(x=>x.Id));}
        var current=await (from h in db.Heads.AsNoTracking() join e in db.Editions.AsNoTracking() on h.CurrentEditionId equals e.Id where active.Contains(h.CourseId)&&allowed.Contains(h.MaterialId) select e.OccurrencesJson).ToArrayAsync(ct);
        var occurrences=current.SelectMany(Json.Read<LibraryOccurrence[]>).Where(x=>x.Replaceable).ToArray();var ids=occurrences.Select(x=>x.CanonicalId).Distinct().ToArray();
        // Source-review is visible, but it does not turn unreviewed imported questions into replacement candidates.
        var pool=await db.Canonicals.AsNoTracking().Where(x=>ids.Contains(x.Id) && x.ReviewState=="reviewed").ToDictionaryAsync(x=>x.Id,ct);
        return occurrences.Where(o=>pool.ContainsKey(o.CanonicalId)).Select(o=>InContext(pool[o.CanonicalId],o)).ToArray();
    }
    public async Task<object> CandidateImages(Guid editionId,Guid occurrenceId,string candidateId,Files files,CancellationToken ct) {
        var edition=await Edition(editionId,ct);var o=Occurrences(edition).SingleOrDefault(x=>x.Id==occurrenceId)??throw new ApiException(404,"题目位置不存在");
        var current=InContext(await db.Canonicals.AsNoTracking().SingleAsync(x=>x.Id==o.CanonicalId,ct),o);
        var candidate=(await SharedCandidates(ct)).FirstOrDefault(x=>x.Id==candidateId&&Score(current,x)!=null)??throw new ApiException(404,"候选不存在");
        Guard.That(Score(current,candidate)!=null,"候选不匹配",404);var payload=await blobs.Payload(candidate,ct);var images=new List<object>();
        foreach(var a in payload.Blocks.SelectMany(WordDocuments.ImageReferences).Select(x=>payload.Assets[x])) {
            await blobs.Read(a.ObjectKey,a.Sha256,ct,16*1024*1024);images.Add(new{sha256=a.Sha256,url=await files.Grant(a.ObjectKey,a.ContentType,"候选题原图",staffId:access.User.Id)});
        }
        return new{images};
    }
    public async Task<LibraryRecommendationResult> Recommend(Guid id,Guid occurrenceId,CancellationToken ct) {
        var edition=await Edition(id,ct); var o=Occurrences(edition).SingleOrDefault(x=>x.Id==occurrenceId)??throw new ApiException(404,"题目位置不存在");
        if(!o.Replaceable) return new("boundary_review","请先核对本题边界，再更换题目",[]);
        var source=InContext(await db.Canonicals.AsNoTracking().SingleAsync(x=>x.Id==o.CanonicalId,ct),o);
        if(string.IsNullOrWhiteSpace(source.Subject)||string.IsNullOrWhiteSpace(source.Stage)) return new("metadata_required","本题学科或学段未核定，暂不自动推荐",[]);
        var matches=(await SharedCandidates(ct)).Select(q=>Score(source,q)).Where(x=>x!=null).Cast<LibraryRecommendation>().OrderByDescending(x=>x.Score).DistinctBy(x=>x.CandidateId).Take(8).ToList();
        var external=await bank.Find(source,id,occurrenceId,ct); matches.AddRange(external.Matches);
        var selected=matches.OrderByDescending(x=>x.Score).Take(12).ToArray();
        return new(selected.Length>0?"matched":"no_match",selected.Length>0?"请核对题目内容和难度，替换后所有老师将看到教材新版":external.Message.Length>0?external.Message:"暂未找到足够相关的题目",selected);
    }
    static HashSet<string> Tokens(string text) {
        var normalized=text.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant(); var words=Regex.Matches(normalized,@"[a-z][a-z0-9]{1,}|[\p{IsCJKUnifiedIdeographs}]{2,}").Select(m=>m.Value); var output=new HashSet<string>();
        foreach(var w in words) if(w[0]>127) {for(var i=0;i<w.Length-1;i++)output.Add(w.Substring(i,2));} else output.Add(w);
        output.ExceptWith(["下列","已知","求值","其中","如下","选项","则有","答案","关于","正确","的是","一个","可以","如图","设有"]); return output;
    }
    public static LibraryRecommendation? Score(LibraryCanonicalQuestion a,LibraryCanonicalQuestion b) {
        if(a.Id==b.Id||a.Subject!=b.Subject||a.Stage!=b.Stage||a.Grade.Length>0&&b.Grade.Length>0&&a.Grade!=b.Grade) return null;
        var tags=Json.Read<string[]>(a.TagsJson).Intersect(Json.Read<string[]>(b.TagsJson),StringComparer.Ordinal).ToArray();
        var x=Tokens(a.Text); var y=Tokens(b.Text); var common=x.Intersect(y).Count(); var similarity=common/(double)Math.Max(1,Math.Max(x.Count,y.Count));
        if(tags.Length==0&&(common<4||similarity<.45))return null;
        var score=Math.Min(1,similarity*.65+Math.Min(2,tags.Length)*.175); var reasons=tags.Length>0?new[]{"相同知识点："+string.Join("、",tags.Take(3))}:new[]{"同学科同学段，题目关键词相近"};
        return new(b.Id,b.Text,b.Subject,b.Stage,b.Grade,Json.Read<string[]>(b.TagsJson),score,reasons,"讲义库",true);
    }
    public async Task<LibraryEdition> Replace(Guid editionId,Guid occurrenceId,LibraryReplacementRequest request,CancellationToken ct) {
        Guard.That(request.RequestId!=Guid.Empty && request.Revision>0 && request.CandidateId is {Length:>0 and <=200},"更换请求无效");
        var before=await Edition(editionId,ct); var requestHash=LibraryObjects.Sha(Json.Write(new {editionId,occurrenceId,request.Revision,request.CandidateId,actor=access.User.Id}));
        var existing=await db.Editions.AsNoTracking().SingleOrDefaultAsync(x=>x.MaterialId==before.MaterialId && x.RequestId==request.RequestId,ct);
        if(existing!=null) {Guard.That(existing.RequestHash==requestHash,"重复请求标识已用于不同操作",409); return existing;}
        var head=await db.Heads.AsNoTracking().SingleAsync(x=>x.MaterialId==before.MaterialId,ct);
        Guard.That(head.Revision==request.Revision && head.CurrentEditionId==before.Id,"教材已有更新，请刷新后重试",409);
        var all=Occurrences(before); var occurrence=all.SingleOrDefault(x=>x.Id==occurrenceId)??throw new ApiException(404,"题目位置不存在");
        Guard.That(occurrence.Replaceable,"本题边界需要核对，暂不能替换",409);
        LibraryCanonicalQuestion replacement;
        if(request.CandidateId.StartsWith("bank:",StringComparison.Ordinal)) replacement=await bank.Resolve(request.CandidateId,editionId,occurrenceId,ct);
        else {
            var source=InContext(await db.Canonicals.AsNoTracking().SingleAsync(x=>x.Id==occurrence.CanonicalId,ct),occurrence);
            replacement=(await SharedCandidates(ct)).FirstOrDefault(x=>x.Id==request.CandidateId&&Score(source,x)!=null)??throw new ApiException(409,"候选已不可用，请重新选择");
            Guard.That(Score(source,replacement)!=null,"候选与当前题目不满足匹配条件",409);
        }
        Guard.That(replacement.Id!=occurrence.CanonicalId,"不能替换成同一道题",409);
        var payload=await blobs.Payload(replacement,ct);
        var rendered=await renderer.Replace(before,occurrence,payload,ct);
        var oldBlocks=all.Max(x=>x.RangeEnd); Guard.That(rendered.Blocks.Length>=oldBlocks-(occurrence.RangeEnd-occurrence.RangeStart),"新版正文缺失",422);
        var sourceDoc=await blobs.Read(before.DocxKey,before.DocxSha256,ct);
        var temp=Path.GetTempFileName(); string[] originalBlocks; try {await File.WriteAllBytesAsync(temp,sourceDoc,ct); originalBlocks=LibraryObjects.Blocks(temp);} finally {File.Delete(temp);}
        var delta=rendered.Blocks.Length-originalBlocks.Length; var replacementLength=occurrence.RangeEnd-occurrence.RangeStart+delta;
        Guard.That(replacementLength>0,"替换后题目为空",422);
        var occurrences=all.Select(o=> {
            var start=o.Id==occurrenceId?o.RangeStart:o.RangeStart>=occurrence.RangeEnd?o.RangeStart+delta:o.RangeStart;
            var end=o.Id==occurrenceId?start+replacementLength:o.RangeStart>=occurrence.RangeEnd?o.RangeEnd+delta:o.RangeEnd;
            Guard.That(start>=0 && end>start && end<=rendered.Blocks.Length,"新版题目定位失败",422);
            return o with {CanonicalId=o.Id==occurrenceId?replacement.Id:o.CanonicalId,Tags=o.Id==occurrenceId?Json.Read<string[]>(replacement.TagsJson):o.Tags,RangeStart=start,RangeEnd=end,BlocksSha256=LibraryDocumentRenderer.BlocksSha256(rendered.Blocks.Skip(start).Take(end-start)),SourceJson=o.Id==occurrenceId?Json.Write(new {kind="replacement",previous=Json.Read<System.Text.Json.JsonElement>(o.SourceJson),candidateId=replacement.Id,previousEditionId=before.Id}):o.SourceJson};
        }).ToArray();
        var after=new LibraryEdition {MaterialId=before.MaterialId,Number=before.Number+1,ParentEditionId=before.Id,ActorStaffId=access.User.Id,ActorName=access.User.Name,RequestId=request.RequestId,RequestHash=requestHash,Title=before.Title,OriginalKey=before.OriginalKey,OriginalSha256=before.OriginalSha256,DocxKey=rendered.DocxKey,DocxSha256=rendered.DocxSha256,PdfKey=rendered.PdfKey,PdfSha256=rendered.PdfSha256,OccurrencesJson=Json.Write(occurrences)};
        // Objects are complete first. A short transaction atomically changes the head, edition and audit.
        await Authorize(before.MaterialId,ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var changed=await db.Heads.Where(x=>x.MaterialId==head.MaterialId && x.Revision==request.Revision && x.CurrentEditionId==before.Id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Revision,x=>x.Revision+1),ct);
        Guard.That(changed==1,"教材已有更新，请刷新后重试",409);
        if(!await db.Canonicals.AnyAsync(x=>x.Id==replacement.Id,ct))db.Canonicals.Add(replacement);
        db.Editions.Add(after); db.Audits.Add(new Audit {StaffId=access.User.Id,Action="library.material.replace-occurrence",TargetId=after.Id}); await db.SaveChangesAsync(ct);
        await db.Heads.Where(x=>x.MaterialId==head.MaterialId).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.CurrentEditionId,after.Id),ct);
        await tx.CommitAsync(ct); return after;
    }
}
