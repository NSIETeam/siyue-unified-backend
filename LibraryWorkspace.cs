using Microsoft.EntityFrameworkCore;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System.Xml.Linq;
using System.Text.Json;
namespace Siyue;

public sealed class LibraryWorkspace(Data db,Access access,IObjects objects,Files files,MaterialQuestionBank bank,LibraryWorkspaceStore store) {
    void Staff()=>Guard.That(access.User.Role is "admin" or "teacher","需要教师账号",403);
    public async Task<LibraryWorkspaceSource[]> Sources(CancellationToken ct){
        access.Admin();var entries=await bank.Entries(ct);var sources=new Dictionary<string,LibraryWorkspaceSource>();
        foreach(var g in entries.Where(e=>e.Kind!="custom").GroupBy(e=>e.SourceId)){
            var first=g.First();var tags=LibraryClassification.Infer(first.SourceTitle,first.CourseName);
            var kp=g.SelectMany(e=>LibraryClassification.Knowledge(e.Subject,e.Lecture+" "+e.Text,e.Tags)).Distinct().ToArray();
            sources[g.Key]=new(g.Key,first.SourceTitle,first.SourceTitle,first.Kind,first.OpenRoute.StartsWith("#material-library?")?first.OpenRoute+"&legacy=1":first.OpenRoute,g.Count(),tags,kp,0,true,"文件名与原课程建议，缺失项待补充");
        }
        var index=await CourseMaterials.ReadLibrary(objects,ct);
        foreach(var entry in index.Courses.Where(c=>c.SharedToTeachers)){
            var course=await db.Courses.AsNoTracking().SingleOrDefaultAsync(c=>c.Id==entry.CourseId&&!c.Retired,ct);if(course==null)continue;
            foreach(var m in (await CourseMaterials.Read(objects,course.Id,ct,true)).Materials){var id="m:"+m.Id;var original=sources.GetValueOrDefault(id);var tags=LibraryClassification.Infer(m.FileName,course.Name);sources[id]=new(id,m.Title,m.FileName,"material","#material-library?legacy=1&course="+m.CourseId+"&book="+m.Id,original?.QuestionCount??0,tags,original?.KnowledgePoints??LibraryClassification.Knowledge(tags.GetValueOrDefault("subject")?.FirstOrDefault()??"",m.Title),0,true,"文件名与原课程建议，缺失项待补充");}
        }
        var archiveLinks=await LibraryArchiveImports.Links(db,store,ct);
        var archiveStates=(await store.Read("archive-status",Array.Empty<LibraryArchiveStatus>(),ct)).ToDictionary(x=>x.SourceId);
        foreach(var a in await store.Archives(ct)){
            var state=archiveStates.GetValueOrDefault(a.Id);var count=entries.Count(e=>archiveLinks.GetValueOrDefault(a.Id)?.Contains(e.SourceId)==true);
            sources[a.Id]=new(a.Id,a.Title,a.FileName,"archive",state!=null?"#material-edition?id="+state.MaterialId+"&editionId="+state.EditionId:"",count,a.SuggestedTags,LibraryClassification.Knowledge(a.SuggestedTags.GetValueOrDefault("subject")?.FirstOrDefault()??"",a.Title),0,true,state?.Note??"原稿归档，尚未拆题校对",a.Aliases,state?.State,state?.CandidateCount??0,state?.BoundaryReviewCount??0);
            if(state!=null)sources.Remove("m:"+state.MaterialId);
        }
        foreach(var key in sources.Keys.ToArray()){var labels=await store.Labels(key,ct);var s=sources[key];sources[key]=s with{Tags=LibraryClassification.Merge(s.Tags,labels.Tags),KnowledgePoints=labels.Revision>0?labels.KnowledgePoints:s.KnowledgePoints,LabelRevision=labels.Revision,ClassificationBasis=labels.Revision>0?"人工维护分类 · "+s.ClassificationBasis:s.ClassificationBasis};}
        return sources.Values.OrderBy(s=>s.Title).ToArray();
    }
    public async Task<LibraryWorkspaceQuestion[]> Questions(CancellationToken ct){
        Staff();var entries=await bank.Entries(ct);var labels=new Dictionary<string,LibraryLabels>();var customs=(await store.Custom(access.User.Id,ct)).ToDictionary(q=>"t:"+q.Id);
        var linked=await LibraryArchiveImports.Links(db,store,ct);var archives=await store.Archives(ct);var originalTags=new Dictionary<string,Dictionary<string,string[]>>();
        foreach(var archive in archives){if(!linked.TryGetValue(archive.Id,out var handouts))continue;var meta=await store.Labels(archive.Id,ct);foreach(var h in handouts)originalTags[h]=LibraryClassification.Merge(archive.SuggestedTags,meta.Tags);}
        var result=new List<LibraryWorkspaceQuestion>();foreach(var q in entries){
            if(!labels.TryGetValue(q.SourceId,out var meta)){meta=await store.Labels(q.SourceId,ct);labels[q.SourceId]=meta;}
            var tags=LibraryClassification.Infer(q.SourceTitle,q.CourseName);if(q.Subject!="未标注"&&!tags.ContainsKey("subject"))tags["subject"]=[q.Subject];if(q.Grade!="未标注"&&!tags.ContainsKey("grade"))tags["grade"]=[q.Grade];
            if(originalTags.TryGetValue(q.SourceId,out var original))tags=LibraryClassification.Merge(original,tags);
            if(customs.TryGetValue(q.Id,out var custom))tags=custom.Tags;
            tags=LibraryClassification.Merge(tags,meta.Tags);
            var kp=LibraryClassification.Knowledge(tags.GetValueOrDefault("subject")?.FirstOrDefault()??q.Subject,q.Lecture+" "+q.Text,q.Tags).Distinct().ToArray();
            result.Add(new(q,tags,kp));
        }return result.ToArray();
    }
    static Dictionary<string,object[]> Facets(IEnumerable<Dictionary<string,string[]>> all)=>LibraryClassification.Dimensions.Keys.ToDictionary(k=>k,k=>all.SelectMany(t=>t.GetValueOrDefault(k)??[]).GroupBy(s=>s).OrderBy(g=>g.Key).Select(g=>(object)new{value=g.Key,count=g.Count()}).ToArray());
    public async Task<object> Catalog(string? q,Dictionary<string,string[]> filters,int page,CancellationToken ct){
        access.Admin();filters=LibraryClassification.Validate(filters);Guard.That(page is >0 and <=10000&&(q??"").Length<=120,"筛选无效");var all=await Sources(ct);
        var result=all.Where(s=>LibraryClassification.Matches(s.Tags,filters)&&(string.IsNullOrWhiteSpace(q)||(s.Title+" "+s.FileName+" "+string.Join(' ',s.KnowledgePoints)+" "+string.Join(' ',s.Locations??[])).Contains(q,StringComparison.OrdinalIgnoreCase))).ToArray();
        return new{items=result.Skip((page-1)*24).Take(24),total=result.Length,page,pageSize=24,dimensions=LibraryClassification.Dimensions,facets=Facets(all.Select(s=>s.Tags)),canClassify=access.User.Role=="admin",counts=new{originals=all.Length,archived=all.Count(s=>s.Kind=="archive"),withReviewedQuestions=all.Count(s=>s.QuestionCount>0)}};
    }
    public async Task<object> Search(string? q,string? knowledge,string? source,Dictionary<string,string[]> filters,int page,CancellationToken ct){
        Staff();filters=LibraryClassification.Validate(filters);Guard.That(page is >0 and <=10000&&(q??"").Length<=120&&(knowledge??"").Length<=80,"筛选无效");var all=await Questions(ct);
        var archiveLinks=await LibraryArchiveImports.Links(db,store,ct);
        var result=all.Where(x=>LibraryClassification.Matches(x.Tags,filters)&&(string.IsNullOrEmpty(source)||x.Question.SourceId==source||archiveLinks.GetValueOrDefault(source)?.Contains(x.Question.SourceId)==true)&&(string.IsNullOrEmpty(knowledge)||x.KnowledgePoints.Contains(knowledge))&&(string.IsNullOrWhiteSpace(q)||(x.Question.Text+" "+x.Question.SourceTitle+" "+string.Join(' ',x.KnowledgePoints)).Contains(q,StringComparison.OrdinalIgnoreCase))).ToArray();
        return new{items=result.Skip((page-1)*24).Take(24),total=result.Length,page,pageSize=24,facets=Facets(all.Select(x=>x.Tags)),knowledgePoints=all.SelectMany(x=>x.KnowledgePoints).Distinct().Order(),dimensions=LibraryClassification.Dimensions};
    }
    public async Task<object> Suggest(LibrarySuggestInput input,CancellationToken ct){
        Staff();ValidatePlan(input.Plan);var filters=LibraryClassification.Validate(input.Filters);Guard.That(input.Exclude==null||input.Exclude.Length<=100,"排除题目过多");
        var archiveLinks=await LibraryArchiveImports.Links(db,store,ct);
        var pool=(await Questions(ct)).Where(x=>LibraryClassification.Matches(x.Tags,filters)&&(string.IsNullOrEmpty(input.SourceId)||x.Question.SourceId==input.SourceId||archiveLinks.GetValueOrDefault(input.SourceId)?.Contains(x.Question.SourceId)==true)).ToArray();
        var used=new HashSet<string>(input.Exclude??[]);var content=new HashSet<string>();var slots=new List<LibraryDraftSlot>();var missing=new List<object>();
        foreach(var row in input.Plan){var candidates=pool.Where(q=>q.KnowledgePoints.Contains(row.KnowledgePoint)).OrderBy(q=>q.Question.Id).ToArray();var found=0;foreach(var q in candidates){if(found==row.Count)break;var identity=LibraryWorkspaceStore.Hash(string.IsNullOrWhiteSpace(q.Question.Text)?q.Question.Id:q.Question.Text.Trim());if(used.Contains(q.Question.Id)||content.Contains(identity))continue;used.Add(q.Question.Id);content.Add(identity);slots.Add(new(Guid.NewGuid(),row.KnowledgePoint,new(q.Question.Id,q.Question.Revision)));found++;}
            if(found<row.Count){missing.Add(new{knowledgePoint=row.KnowledgePoint,requested=row.Count,found,missing=row.Count-found});for(var n=found;n<row.Count;n++)slots.Add(new(Guid.NewGuid(),row.KnowledgePoint,null));}}
        return new{slots,missing,strictFilters=true,message=missing.Count>0?"部分知识点题量不足，已保留空位；可调整条件或自供新题，不自动跨地区、班型、年级或学科补题":"已按知识点和筛选条件填充，请核对题目后导出"};
    }
    public static void ValidatePlan(LibraryCoursePlan[]? plan){Guard.That(plan is {Length:>0 and <=30}&&plan.All(p=>p!=null&&p.KnowledgePoint!=null&&p.KnowledgePoint.Trim().Length is >0 and <=80&&p.Count is >0 and <=50)&&plan.Sum(p=>p.Count)<=50&&plan.Select(p=>p.KnowledgePoint).Distinct().Count()==plan.Length,"请设置1至30个不同知识点，总题量不超过50题");}
    public async Task<LibraryDraft[]> Drafts(CancellationToken ct){Staff();return (await store.List<LibraryDraft>("drafts/"+access.User.Id.ToString("N"),ct)).OrderByDescending(d=>d.UpdatedAt).ToArray();}
    public async Task<LibraryDraft> Draft(Guid id,CancellationToken ct){Staff();return await store.Read<LibraryDraft?>("drafts/"+access.User.Id.ToString("N")+"/"+id.ToString("N"),null,ct)??throw new ApiException(404,"组题方案不存在");}
    public async Task<LibraryDraft> SaveDraft(Guid id,LibraryDraft input,CancellationToken ct){
        Staff();Guard.That(id!=Guid.Empty&&input.Id==id&&input.Title!=null&&input.Title.Trim().Length is >0 and <=100&&DateOnly.TryParseExact(input.Date,"yyyy-MM-dd",out _),"方案标题或日期无效");ValidatePlan(input.Plan);LibraryClassification.Validate(input.Filters);
        Guard.That(input.Slots!=null&&input.Slots.Length<=50&&input.Slots.Select(s=>s.Id).Distinct().Count()==input.Slots.Length&&input.Slots.All(s=>s.Id!=Guid.Empty&&input.Plan.Any(p=>p.KnowledgePoint==s.KnowledgePoint)),"题位无效");
        var selected=input.Slots.Where(s=>s.Question!=null).Select(s=>s.Question!).ToArray();Guard.That(selected.Select(s=>s.Id).Distinct().Count()==selected.Length,"不能重复选同一道题");
        var current=(await Questions(ct)).ToDictionary(q=>q.Question.Id);Guard.That(selected.All(q=>current.TryGetValue(q.Id,out var x)&&x.Question.Revision==q.Revision),"题目已更新或无权使用，请重新选题",409);
        Guard.That(input.Slots.Where(s=>s.Question!=null).All(s=>LibraryClassification.Matches(current[s.Question!.Id].Tags,input.Filters)&&current[s.Question.Id].KnowledgePoints.Contains(s.KnowledgePoint)),"所选题目不符合当前知识点或分类条件，请重新筛选",409);
        return await store.Update<LibraryDraft?>("drafts/"+access.User.Id.ToString("N")+"/"+id.ToString("N"),null,old=>{Guard.That((old?.Revision??0)==input.Revision,"方案已在其他窗口修改，请重新载入",409);return input with{Revision=input.Revision+1,UpdatedAt=Clock.Now};},ct)??throw new IOException();
    }
    public async Task<object> Export(Guid id,int revision,Guid requestId,CancellationToken ct){
        var draft=await Draft(id,ct);Guard.That(draft.Revision==revision,"方案已更新，请刷新",409);Guard.That(draft.Slots.Length==draft.Plan.Sum(p=>p.Count)&&draft.Slots.All(s=>s.Question!=null)&&draft.Plan.All(p=>draft.Slots.Count(s=>s.KnowledgePoint==p.KnowledgePoint)==p.Count),"仍有未填充题位，请补全后再导出");
        var current=(await Questions(ct)).ToDictionary(q=>q.Question.Id);
        Guard.That(draft.Slots.All(s=>current.TryGetValue(s.Question!.Id,out var q)&&q.Question.Revision==s.Question.Revision&&LibraryClassification.Matches(q.Tags,draft.Filters)&&q.KnowledgePoints.Contains(s.KnowledgePoint)),"题目或分类已更新，请重新核对并保存方案",409);
        return await bank.Create(new(draft.Title,string.Join("、",draft.Plan.Select(p=>p.KnowledgePoint)).Substring(0,Math.Min(80,string.Join("、",draft.Plan.Select(p=>p.KnowledgePoint)).Length)),draft.Date,draft.Slots.Select(s=>s.Question!).ToArray(),requestId,draft.Slots.Select(s=>s.KnowledgePoint).ToArray()),ct);
    }
    public async Task<object> SourceFile(string id,CancellationToken ct){
        access.Admin();var source=(await Sources(ct)).SingleOrDefault(s=>s.Id==id)??throw new ApiException(404,"原稿不存在或无权访问");
        if(source.Kind=="archive"){var a=(await store.Archives(ct)).Single(s=>s.Id==id);return new{url=await files.Grant(a.ObjectKey,Mime(a.FileName),a.FileName,staffId:access.User.Id),fileName=a.FileName};}
        return new{openRoute=source.OpenRoute};
    }
    static string Mime(string file)=>Path.GetExtension(file).ToLowerInvariant() switch{".pdf"=>"application/pdf",".docx"=>WordDocuments.DocxType,".png"=>"image/png",".jpg" or ".jpeg"=>"image/jpeg",_=>"application/octet-stream"};
    public async Task<LibraryLabels> SaveLabels(string id,LibraryLabels input,CancellationToken ct){access.Admin();Guard.That((await Sources(ct)).Any(s=>s.Id==id),"讲义不存在",404);var tags=LibraryClassification.Validate(input.Tags);Guard.That(input.KnowledgePoints!=null&&input.KnowledgePoints.Length<=30&&input.KnowledgePoints.All(k=>k!=null&&k.Trim().Length is >0 and <=80),"知识点格式无效");var saved=await store.Update("labels/"+LibraryWorkspaceStore.Hash(id),new LibraryLabels(0,[],[]),old=>{Guard.That(old.Revision==input.Revision,"分类已更新，请刷新",409);return input with{Tags=tags,KnowledgePoints=input.KnowledgePoints.Select(s=>s.Trim()).Distinct().ToArray(),Revision=input.Revision+1,UpdatedBy=access.User.Id,UpdatedAt=Clock.Now};},ct);db.Audits.Add(new Audit{StaffId=access.User.Id,Action="library.classification.update",TargetId=access.User.Id});await db.SaveChangesAsync(ct);return saved;}
    public async Task<LibraryCustomQuestion> Custom(LibraryCustomInput input,CancellationToken ct){
        Staff();Guard.That(input.RequestId!=Guid.Empty&&input.Text!=null&&input.Answer!=null&&input.Source!=null&&input.Text.Length<=20000&&(input.Text.Trim().Length>=4||!string.IsNullOrEmpty(input.ImageBase64))&&input.Answer.Length<=20000&&input.Source.Length<=500,"请填写完整题干，题干和解析各不超过2万字");
        var tags=LibraryClassification.Validate(input.Tags);Guard.That(tags.GetValueOrDefault("subject")?.Length==1&&tags.GetValueOrDefault("grade")?.Length==1,"自供题必须明确学科和年级");Guard.That(input.KnowledgePoints!=null&&input.KnowledgePoints.Length is >0 and <=20&&input.KnowledgePoints.All(k=>k!=null&&k.Trim().Length is >0 and <=80),"请标注知识点");
        Guard.That(input.ImageBase64==null||input.ImageBase64.Length<=14_000_000,"图片请控制在10MB内");
        var path="custom/"+access.User.Id.ToString("N")+"/"+input.RequestId.ToString("N");var prior=await store.Read<LibraryCustomQuestion?>(path,null,ct);if(prior!=null){Guard.That((prior.ImageKey==null)==string.IsNullOrEmpty(input.ImageBase64),"请求编号已用于不同图片",409);if(prior.ImageKey!=null){byte[] supplied;try{supplied=Convert.FromBase64String(input.ImageBase64!);}catch(FormatException){throw new ApiException(400,"图片编码无效");}Guard.That(prior.ImageKey.EndsWith(LibraryObjects.Sha(supplied)),"请求编号已用于不同图片",409);}Guard.That(prior.Text==input.Text.Trim()&&prior.Answer==input.Answer&&Json.Write(prior.Tags)==Json.Write(tags)&&prior.Source==input.Source&&prior.KnowledgePoints.SequenceEqual(input.KnowledgePoints),"请求编号已用于不同题目",409);return prior;}
        Guard.That((await store.Custom(access.User.Id,ct)).Length<500,"自供题数量较多，请联系管理员整理",429);
        byte[]? image=null; if(!string.IsNullOrEmpty(input.ImageBase64)){Guard.That(input.ImageBase64.Length<=14_000_000,"图片请控制在10MB内");try{image=Convert.FromBase64String(input.ImageBase64);}catch(FormatException){throw new ApiException(400,"图片编码无效");}Guard.That(image.Length is >0 and <=10_000_000,"图片大小无效");}
        var package=WordDocuments.CustomQuestionPackage(input.Text.Trim(),image);var bytes=package.Docx;var hash=LibraryObjects.Sha(bytes);var key="library-workspace/custom/"+access.User.Id.ToString("N")+"/"+hash+".docx";await objects.Put(key,new MemoryStream(bytes),WordDocuments.DocxType,ct);
        string? imageKey=null;if(image!=null){imageKey="library-workspace/custom/"+access.User.Id.ToString("N")+"/"+LibraryObjects.Sha(image);await objects.Put(imageKey,new MemoryStream(image),package.Mime!,ct);}
        var created=new LibraryCustomQuestion(input.RequestId,1,input.Text.Trim(),input.Answer,input.KnowledgePoints,tags,input.Source,key,hash,Json.Write(package.Blocks),false,Clock.Now,imageKey,package.Mime);
        return await store.Update<LibraryCustomQuestion?>(path,null,old=>{Guard.That(old==null,"题目已保存，请刷新",409);return created;},ct)??throw new IOException();
    }
    public async Task<LibraryCustomQuestion> ConfirmCustom(Guid id,int revision,CancellationToken ct){Staff();var path="custom/"+access.User.Id.ToString("N")+"/"+id.ToString("N");return await store.Update<LibraryCustomQuestion?>(path,null,old=>{Guard.That(old!=null,"自供题不存在",404);Guard.That(old!.Revision==revision,"自供题已更新",409);return old with{Confirmed=true,Revision=old.Revision+1};},ct)??throw new IOException();}
}
