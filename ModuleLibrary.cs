using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
namespace Siyue;

public sealed record ModuleLibraryBook(string Id,string Title,string Category,string Subject,string Grade,string Region,string Kind,
    string[]? Subjects=null,string[]? Grades=null,string[]? Regions=null,string[]? ClassTypes=null,
    ModuleLibraryFormat[]? Formats=null);
public sealed record ModuleLibraryFormat(string Id,string Format);
public sealed record ModuleLibraryQuestion(string Id,string Revision,string Label,string Text,bool HasPreview,string? PreviewPath);
public sealed record ModuleLibraryNote(string Id,string Revision,string Text,int BeforeQuestionIndex,bool HasPreview=false,string? PreviewPath=null);
public sealed record ModuleLibraryModule(string Id,string Title,string Region,string Difficulty,ModuleLibraryQuestion[] Questions,string[] Notes,ModuleLibraryNote[] NoteRows);
public sealed record ModuleLibraryLecture(string Id,int Sequence,string Title,ModuleLibraryModule[] Modules);
public sealed record ModuleLibraryDetail(ModuleLibraryBook Book,string? PreviewUrl,ModuleLibraryLecture[] Lectures,string? Notice=null);

public sealed partial class ModuleLibrary(Data db,Access access,LibraryWorkspace library,LibraryWorkspaceStore labels,
    ResearchStore research,IConfiguration config,IObjects objects,Files files,LibraryObjects blobs,WordDocuments words,LibraryEditDb editions,IMemoryCache locations,MaterialQuestionBank bankIndex)
{
    sealed record Source(ModuleLibraryBook Card,string File,string Key,Guid? Course,Guid? Id,string Version,
        CourseMaterial? Material=null,BookImport? Book=null,Handout? Handout=null,ResearchDraft? Draft=null,LibraryArchiveSource? Archive=null);
    Dictionary<string,Source>? catalog;
    readonly Dictionary<string,Source> loaded=[];
    readonly Dictionary<string,ModuleLibraryDetail> details=[];
    LibraryWorkspaceQuestion[]? questions;
    Task<LibraryWorkspaceQuestion[]> Bank(CancellationToken ct) => questions!=null?Task.FromResult(questions):ReadBank(ct);
    async Task<LibraryWorkspaceQuestion[]> ReadBank(CancellationToken ct) => questions=await library.Questions(ct);
    static string One(Dictionary<string,string[]> tags,string key) => tags.GetValueOrDefault(key)?.FirstOrDefault()??"";
    const int PageSize=24;

    async Task<Dictionary<string,Source>> Sources(CancellationToken ct,string? target=null)
    {
        if(catalog!=null)return catalog;
        var actor=access.User;
        Guard.That(actor.Role is "admin" or "teacher" && await db.Staff.AnyAsync(x=>x.Id==actor.Id&&x.Enabled&&x.Role==actor.Role,ct),"需要有效教师账号",403);
        var type=target?.Split('-',2)[0];Guid wanted=Guid.Empty;
        if(target!=null)Guard.That(target.Length<=100 && target.Contains('-') && (type=="archive"||Guid.TryParse(target[(type!.Length+1)..],out wanted)),"讲义编号无效",404);
        bool Want(string kind)=>target==null || type==kind;
        var result=new Dictionary<string,Source>();
        string Locate(Guid material)=>labels.Root+":"+actor.Id+":"+material;
        var courses=await db.Courses.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x=>x.Id,x=>x.Name,ct);
        var originals=Want("file")?await TeacherOriginals.Query(db,actor).Where(f=>target==null||f.Id==wanted&&db.Documents.Any(d=>d.Id==f.Id&&d.Kind=="file"&&d.MaterialKind=="handout")).ToArrayAsync(ct):[];
        var books=Want("book")?await TeacherLibraryAccess.Books(db,actor).AsNoTracking().Where(b=>target==null||b.Id==wanted).ToArrayAsync(ct):[];
        var split=TeacherLibraryAccess.SplitHandouts(db);
        var handouts=Want("handout")?await (from h in TeacherLibraryAccess.Handouts(db,actor).AsNoTracking()
            join l in db.Lectures.IgnoreQueryFilters() on h.LectureId equals l.Id
            where (target==null||h.Id==wanted)&&!split.Contains(h.Id) select new {H=h,l.CourseId}).ToArrayAsync(ct):[];
        var used=new HashSet<Guid>();
        void Add(string kind,Guid? id,string title,string file,string key,Guid? course,string version,
            CourseMaterial? material=null,BookImport? book=null,Handout? handout=null,ResearchDraft? draft=null,
            Dictionary<string,string[]>? tags=null,LibraryArchiveSource? archive=null)
        {
            var sid=kind+"-"+(archive is null?id.ToString():LibraryObjects.Sha(archive.Id));
            var t=LibraryClassification.Merge(LibraryClassification.Infer(file+" "+title,course.HasValue?courses.GetValueOrDefault(course.Value,""):""),tags??[]);
            if(!string.IsNullOrWhiteSpace(draft?.Subject)) t["subject"]=[draft.Subject];
            if(!string.IsNullOrWhiteSpace(draft?.Grade)) t["grade"]=[LibraryClassification.NormalizeValue("grade",draft.Grade)];
            if(!string.IsNullOrWhiteSpace(draft?.Region)) t["region"]=[LibraryClassification.NormalizeValue("region",draft.Region)];
            var card=ApplyTags(new(sid,title,"","","","",kind),t);
            result[sid]=new(card,file,key,course,id,version,material,book,handout,draft,archive);
        }
        foreach(var b in books){used.Add(b.Id);Add("book",b.Id,Path.GetFileNameWithoutExtension(b.FileName),b.FileName,b.OriginalKey,b.CourseId,b.Revision.ToString(),book:b,tags:(await labels.Labels("b:"+b.Id,ct)).Tags);}
        foreach(var row in handouts){var h=row.H;used.Add(h.Id);Add("handout",h.Id,Path.GetFileNameWithoutExtension(h.FileName),h.FileName,h.OriginalKey,row.CourseId,h.Revision.ToString(),handout:h,tags:(await labels.Labels("h:"+h.Id,ct)).Tags);}
        foreach(var f in originals.Where(f=>!used.Contains(f.Id)))Add("file",f.Id,Path.GetFileNameWithoutExtension(f.FileName),f.FileName,f.Key,f.CourseId,f.Version.ToString());
        var bound=!Want("material")?[]:actor.Role=="admin"?courses.Keys.ToArray():await TeacherLibraryAccess.BoundCourses(db,actor.Id).Distinct().ToArrayAsync(ct);
        if(type=="material"){
            var course=locations.Get<Guid?>(Locate(wanted))??await editions.Heads.AsNoTracking().Where(h=>h.MaterialId==wanted).Select(h=>(Guid?)h.CourseId).SingleOrDefaultAsync(ct);
            if(course is {} c)bound=bound.Where(x=>x==c).ToArray();
        }
        var manifests=new System.Collections.Concurrent.ConcurrentDictionary<Guid,CourseMaterialManifest>();
        await Parallel.ForEachAsync(bound,new ParallelOptions{MaxDegreeOfParallelism=6,CancellationToken=ct},async (c,token)=>{
            manifests[c]=await CourseMaterials.Read(objects,c,token);
        });
        foreach(var c in bound)foreach(var m in manifests[c].Materials.Where(m=>target==null||m.Id==wanted)){
            locations.Set(Locate(m.Id),c,TimeSpan.FromMinutes(20));
            Add("material",m.Id,m.Title,m.FileName,m.ObjectKey,c,m.SourceSha256,material:m,tags:(await labels.Labels("m:"+m.Id,ct)).Tags);
        }
        if(actor.Role=="admin" && (Want("archive") || Want("material") && result.Count>0)){
            var aliases=await labels.Read("archive-status",Array.Empty<LibraryArchiveStatus>(),ct);
            foreach(var a in await labels.Archives(ct)){
                var alias=aliases.FirstOrDefault(x=>x.SourceId==a.Id);
                if(target!=null && !(type=="archive" && target=="archive-"+LibraryObjects.Sha(a.Id) || type=="material"&&alias?.MaterialId==wanted))continue;
                var tags=LibraryClassification.Merge(a.SuggestedTags,(await labels.Labels(a.Id,ct)).Tags);
                if(alias!=null && result.TryGetValue("material-"+alias.MaterialId,out var existing)){
                    var card=existing.Card;
                    var prior=new Dictionary<string,string[]> {
                        ["subject"]=card.Subjects??[],["grade"]=card.Grades??[],["region"]=card.Regions??[],["classType"]=card.ClassTypes??[]};
                    result[card.Id]=existing with {Card=ApplyTags(card,LibraryClassification.Merge(prior,tags)),
                        Archive=string.Equals(Path.GetFileName(existing.File),Path.GetFileName(a.FileName),StringComparison.OrdinalIgnoreCase)?a:existing.Archive};
                }else Add("archive",null,a.Title,a.FileName,a.ObjectKey,null,a.Sha256,tags:tags,archive:a);
            }
        }
        if(Want("mine") && (Guid.TryParse(config["Research:OwnerStaffId"],out var owner)&&owner==actor.Id ||
           config.GetSection("Research:MemberStaffIds").GetChildren().Any(x=>Guid.TryParse(x.Value,out var member)&&member==actor.Id)))
            foreach(var d in (target==null?await research.List(actor.Id,ct):[await research.Load(actor.Id,wanted,ct)]))Add("mine",d.Id,d.Title,d.FileName,"",null,d.Revision.ToString(),draft:d);
        if(target==null)catalog=result;
        return result;
    }

    static ModuleLibraryBook ApplyTags(ModuleLibraryBook card,Dictionary<string,string[]> tags)
    {
        var subject=One(tags,"subject");
        return card with {Subject=subject,Category=subject.Length>0?subject:"待分类",Grade=One(tags,"grade"),Region=One(tags,"region"),
            Subjects=tags.GetValueOrDefault("subject")??[],Grades=tags.GetValueOrDefault("grade")??[],
            Regions=tags.GetValueOrDefault("region")??[],ClassTypes=tags.GetValueOrDefault("classType")??[]};
    }

    static LibraryShelfFormats.Entry FormatSource(Source s)
    {
        var card=s.Card;
        var classification=string.Join(";",new[]{card.Subjects,card.Grades,card.Regions,card.ClassTypes}
            .Select(a=>string.Join(",",(a??[]).Order(StringComparer.Ordinal))));
        if(s.Archive is {} a) return new(card.Id,s.File,"archive|"+classification,a.Aliases);
        if(s.Material is {} m) return new(card.Id,s.File,
            string.Join("|","course",m.CourseId,m.Role,m.Audience,string.Join(",",m.LectureIds.Order()),classification),
            [m.OriginalRelativePath]);
        return new(card.Id,s.File,"",[]);
    }

    public async Task<object> Books(string? q,string? category,string? subject,string? grade,string? region,int page,CancellationToken ct,string? classType=null)
    {
        Guard.That(page is >=1 and <=10000 && (q?.Length??0)<=120 && (category?.Length??0)<=80 && (subject?.Length??0)<=60 &&
            (grade?.Length??0)<=60 && (region?.Length??0)<=60 && (classType?.Length??0)<=60,"讲义筛选无效");
        var query=q?.Trim();
        string? Norm(string key,string? value)=>string.IsNullOrWhiteSpace(value)?null:LibraryClassification.NormalizeValue(key,value);
        grade=Norm("grade",grade);region=Norm("region",region);subject=Norm("subject",subject);classType=Norm("classType",classType);
        var sources=await Sources(ct);
        var groups=LibraryShelfFormats.Group(sources.Values.Select(FormatSource));
        // Scope and aliases were resolved only from sources already permitted to this caller.
        // Do not delete or alias the original IDs; a format button opens its exact source.
        var baseCards=groups.Where(g=>string.IsNullOrEmpty(query)||g.Members.Any(id=>{
                var row=sources[id];var card=row.Card;
                return (card.Title+" "+row.File+" "+string.Join(" ",(card.Subjects??[]).Concat(card.Grades??[]).Concat(card.Regions??[]).Concat(card.ClassTypes??[])))
                    .Contains(query,StringComparison.OrdinalIgnoreCase);
            }))
            .Select(g=>g.Members.Length==1?sources[g.Primary].Card:sources[g.Primary].Card with {
                Formats=g.Members.Select(id=>new ModuleLibraryFormat(id,LibraryShelfFormats.Format(sources[id].File))).ToArray()
            }).ToArray();
        bool InCategory(ModuleLibraryBook b)=>string.IsNullOrWhiteSpace(category)||b.Category==category;
        bool InSubject(ModuleLibraryBook b)=>subject==null||b.Subjects!.Contains(subject);
        bool InGrade(ModuleLibraryBook b)=>grade==null||b.Grades!.Contains(grade);
        bool InRegion(ModuleLibraryBook b)=>region==null||b.Regions!.Contains(region);
        bool InTier(ModuleLibraryBook b)=>classType==null||b.ClassTypes!.Contains(classType);
        var items=baseCards.Where(InCategory).Where(InSubject).Where(InGrade).Where(InRegion).Where(InTier)
            .OrderBy(b=>b.Category).ThenBy(b=>b.Title).ThenBy(b=>b.Id).ToArray();
        static object[] Facet(IEnumerable<ModuleLibraryBook> rows,Func<ModuleLibraryBook,IEnumerable<string>> axis)=>
            rows.SelectMany(axis).Where(x=>!string.IsNullOrWhiteSpace(x)).GroupBy(x=>x,StringComparer.Ordinal)
            .OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>(object)new{name=x.Key,count=x.Count()}).ToArray();
        return new {
            items=items.Skip((page-1)*PageSize).Take(PageSize),
            categories=Facet(baseCards.Where(InSubject).Where(InGrade).Where(InRegion).Where(InTier),b=>[b.Category]),
            subjects=Facet(baseCards.Where(InCategory).Where(InGrade).Where(InRegion).Where(InTier),b=>b.Subjects!),
            grades=Facet(baseCards.Where(InCategory).Where(InSubject).Where(InRegion).Where(InTier),b=>b.Grades!),
            regions=Facet(baseCards.Where(InCategory).Where(InSubject).Where(InGrade).Where(InTier),b=>b.Regions!),
            classTypes=Facet(baseCards.Where(InCategory).Where(InSubject).Where(InGrade).Where(InRegion),b=>b.ClassTypes!),
            total=items.Length,page,pageSize=PageSize,selection=new{category,subject,grade,region}
        };
    }
    async Task<Source> Allowed(string id,CancellationToken ct)
    {
        if(loaded.TryGetValue(id,out var cached))return cached;
        return loaded[id]=(await Sources(ct,id)).GetValueOrDefault(id)??throw new ApiException(404,"讲义不存在或当前账号无权查看");
    }
    static ModuleLibraryQuestion BankQuestion(LibraryWorkspaceQuestion q)=>new(q.Question.Id,q.Question.Revision,q.Question.Label,q.Question.Text,true,
        "/material-question-bank/question?id="+Uri.EscapeDataString(q.Question.Id));
    internal static string Difficulty(string text)
    {
        if(Regex.IsMatch(text,"进阶|拓展|挑战|拔高|竞赛|压轴|困难|较难|难题"))return "进阶";
        if(Regex.IsMatch(text,"基础|入门|预习|简单|容易"))return "基础";
        if(Regex.IsMatch(text,"中等|巩固|综合|能力提升|提高"))return "中等";
        return "未标注";
    }
    static string ModuleLevel(string title,string bookTitle) => Difficulty(title) is var level && level!="未标注"?level:Difficulty(bookTitle);
    static string GroupTitle(string family,string[] tags)
    {
        var sep=family.LastIndexOf(':');if(sep>0&&!BookStructure.IsHeading(family[..sep].Trim()))return family[..sep].Trim();
        var known=tags.FirstOrDefault(t=>Regex.IsMatch(t,"模块|典型例题|基础巩固|能力提升|拓展探究|课后作业|随堂练习|知识梳理"));
        return known??(family.Contains("例")?"例题讲解":family.Contains("练")?"随堂练习":"讲内习题");
    }
    static ModuleLibraryModule[] Groups(Source s,string lid,IEnumerable<(LibraryWorkspaceQuestion Q,string Group)> ordered)
    {
        var groups=new List<ModuleLibraryModule>();
        foreach(var row in ordered){
            var last=groups.LastOrDefault();var name=row.Group;
            if(last==null || last.Title!=name)groups.Add(new(lid+"-m"+(groups.Count+1),name,s.Card.Region,ModuleLevel(name,s.Card.Title),[BankQuestion(row.Q)],[],[]));
            else groups[^1]=last with{Questions=[..last.Questions,BankQuestion(row.Q)]};
        }return groups.ToArray();
    }
    async Task<ModuleLibraryLecture> HandoutLecture(Source s,Handout h,int seq,string title,string lid,CancellationToken ct)
    {
        var rows=await db.Questions.AsNoTracking().Where(q=>q.HandoutId==h.Id).OrderBy(q=>q.Order).ThenBy(q=>q.Id)
            .Select(q=>new{q.Id,q.Family,q.Confirmed,q.BlocksJson}).ToArrayAsync(ct);
        var available=(rows.Any(q=>q.Confirmed)?await bankIndex.EntriesForSource(h.Id,null,null,ct):[]).Where(q=>q.Question.SourceId=="h:"+h.Id).ToDictionary(q=>q.Question.Id);
        var ordered=rows.Where(q=>available.ContainsKey("h:"+q.Id)).Select(q=>(available["h:"+q.Id],GroupTitle(q.Family,[]))).ToArray();
        var fallback=new ModuleLibraryLecture(lid,seq,title,Groups(s,lid,ordered));
        var child=s with {File=h.FileName, Key=h.OriginalKey,Version=h.Id+"-"+h.Revision,Handout=h,Book=null};
        var structure=rows.Where(q=>available.ContainsKey("h:"+q.Id)).ToDictionary(q=>"h:"+q.Id,q=>Json.Read<ContentBlock[]>(q.BlocksJson));
        var parsed=await ReadOriginal(child,ct,fallback,ordered,requireReviewed:rows.Length>0,reviewedBlocks:structure);
        return parsed.FirstOrDefault(l=>l.Modules.Length>0)??fallback;
    }

    public async Task<ModuleLibraryDetail> Open(string id,CancellationToken ct)
    {
        var s=await Allowed(id,ct);
        if(details.TryGetValue(id,out var seen))return seen;
        ModuleLibraryLecture[] lectures=[];
        string? notice=null;
        if(s.Book is {} book) {
            var rows=Json.Read<BookSection[]>(book.SectionsJson).Where(l=>l.Kind=="lesson").ToArray();
            if(rows.Any(l=>l.HandoutId.HasValue)){
                var ids=rows.Select(l=>l.HandoutId).ToArray();
                var handouts=await TeacherLibraryAccess.Handouts(db,access.User).AsNoTracking().Where(h=>ids.Contains(h.Id)).ToDictionaryAsync(h=>h.Id,ct);
                var parts=new List<ModuleLibraryLecture>();
                foreach(var l in rows){
                    var lid="l"+(parts.Count+1);
                    parts.Add(l.HandoutId.HasValue && handouts.TryGetValue(l.HandoutId.Value,out var h)
                        ?await HandoutLecture(s,h,l.Sequence,l.Title,lid,ct):new(lid,l.Sequence,l.Title,[]));
                }
                lectures=parts.ToArray();
            }else lectures=await ReadOriginal(s,ct);
        }else if(s.Handout is {} h){
            var l=await db.Lectures.IgnoreQueryFilters().AsNoTracking().SingleAsync(x=>x.Id==h.LectureId,ct);
            lectures=[await HandoutLecture(s,h,l.Sequence,l.Title,"l1",ct)];
        }else if(s.Material is {} m){
            var data=await MaterialLectures(s,m,ct);
            lectures=data??await ReadOriginal(s,ct);
        }else if(s.Draft is {} d)lectures=DraftLectures(s,d);
        else lectures=await ReadOriginal(s,ct);
        if(!lectures.Any(l=>l.Modules.Length>0))notice="此讲义尚无可组装的模块，可查看原稿。";
        return details[id]=new(s.Card,s.Key.Length>0 || s.Draft?.FileName.Length>0?"/module-library/books/"+id+"/original":null,lectures,notice);
    }

    async Task<ModuleLibraryLecture[]?> MaterialLectures(Source s,CourseMaterial m,CancellationToken ct)
    {
        var list=await db.Lectures.IgnoreQueryFilters().AsNoTracking().Where(l=>l.CourseId==m.CourseId&&l.ClassId==null&&m.LectureIds.Contains(l.Id)).ToArrayAsync(ct);
        var structure=CourseMaterialSectionIndex.Read(m,list);
        var head=await editions.Heads.AsNoTracking().SingleOrDefaultAsync(h=>h.MaterialId==m.Id,ct);
        if(head?.CurrentEditionId==null){
            var raw=await ReadOriginal(s,ct);
            if(structure.Lectures.Length==0)return raw;
            if(structure.Lectures.Length==1 && raw.Length<=1){
                var linked=structure.Lectures[0];
                return [new(raw.FirstOrDefault()?.Id??linked.Id.ToString("N"),linked.Sequence,linked.Title,raw.FirstOrDefault()?.Modules??[])];
            }
            var indexed=structure.Lectures.Select(l=>{
                var parsed=raw.FirstOrDefault(r=>r.Sequence==l.Sequence && BookStructure.TitleKey(r.Title)==BookStructure.TitleKey(l.Title));
                return parsed??new ModuleLibraryLecture(l.Id.ToString("N"),l.Sequence,l.Title,[]);
            }).ToList();
            foreach(var other in raw.Where(l=>!indexed.Any(x=>x.Id==l.Id)))
                indexed.Add(other.Title==s.Card.Title?other with{Sequence=0,Title="待归属讲次"}:other);
            return indexed.ToArray();
        }
        var ed=await editions.Editions.AsNoTracking().SingleAsync(e=>e.Id==head.CurrentEditionId,ct);
        var bank=(await bankIndex.EntriesForSource(null,m.CourseId,m.Id,ct)).Where(q=>q.Question.SourceId=="m:"+m.Id).ToDictionary(q=>q.Question.Id);
        var rows=LibraryEditing.Occurrences(ed).OrderBy(o=>o.Order).Where(o=>bank.ContainsKey("c:"+ed.Id+":"+o.Id)).ToArray();
        var found=new HashSet<Guid>();var result=new List<ModuleLibraryLecture>();
        var byLecture=structure.Lectures.SelectMany(l=>l.QuestionIds.Select(q=>(q,l.Id))).ToLookup(x=>x.q,x=>x.Id);
        foreach(var l in structure.Lectures){
            var lid=l.Id.ToString("N");
            var section=rows.Where(o=>structure.Lectures.Length==1||byLecture[o.Id].Distinct().SequenceEqual([l.Id])).ToArray();
            found.UnionWith(section.Select(o=>o.Id));
            result.Add(new(lid,l.Sequence,l.Title,Groups(s,lid,section.Select(o=>(bank["c:"+ed.Id+":"+o.Id],GroupTitle(o.Label,o.Tags??[]))))));
        }
        var rest=rows.Where(o=>!found.Contains(o.Id)).ToArray();
        if(rest.Length>0 || result.Count==0)result.Add(new("unassigned",result.Count==0?1:0,result.Count==0?s.Card.Title:"待归属讲次",
            Groups(s,"unassigned",rest.Select(o=>(bank["c:"+ed.Id+":"+o.Id],GroupTitle(o.Label,o.Tags??[]))))));
        if(ed.DocxKey!=""){
            var original=s with { File=ed.Title+".docx", Key=ed.DocxKey, Version=ed.DocxSha256 };
            try {
                var master=await Master(original,ct);
                if(master!=null){
                    var blocks=BookStructure.Read(master);
                    var every=LibraryEditing.Occurrences(ed).OrderBy(o=>o.RangeStart).ToArray();
                    if(every.All(o=>o.RangeStart>=0 && o.RangeEnd>o.RangeStart && o.RangeEnd<=blocks.Length)
                       && every.Zip(every.Skip(1)).All(pair=>pair.First.RangeEnd<=pair.Second.RangeStart)){
                        var detected=BookStructure.Detect(blocks).Where(l=>l.Kind=="lesson").ToArray();
                        var ranges=detected.Length>0?detected:result.Count==1?[new BookSection(0,blocks.Length,result[0].Sequence,result[0].Title)]:
                            EditionRanges(structure,every,blocks.Length);
                        var parsed=new List<ModuleLibraryLecture>();
                        for(var j=0;j<ranges.Length;j++){
                            var r=ranges[j]; var lid="edition-l"+j;
                            var annotated=every.Where(o=>o.RangeStart>=r.Start&&o.RangeEnd<=r.End)
                                .ToDictionary(o=>o.RangeStart-r.Start,o=>(o.RangeEnd-r.Start,bank.GetValueOrDefault("c:"+ed.Id+":"+o.Id)));
                            var modules=ParseModules(original,lid,blocks[r.Start..r.End],master,null,true,annotated);
                            parsed.Add(new(lid,r.Sequence,r.Title,modules));
                        }
                        if(parsed.Any(l=>l.Modules.Length>0)){
                            var included=parsed.SelectMany(l=>l.Modules).SelectMany(m=>m.Questions).Select(q=>q.Id).ToHashSet();
                            foreach(var old in result){
                                var restModules=old.Modules.Select(mod=>mod with {Questions=mod.Questions.Where(x=>!included.Contains(x.Id)).ToArray()})
                                    .Where(mod=>mod.Questions.Length>0).ToArray();
                                if(restModules.Length>0 || old.Id!="unassigned" && !parsed.Any(l=>l.Sequence==old.Sequence || l.Title==old.Title))
                                    parsed.Add(old with {Modules=restModules});
                            }
                            result=parsed;
                        }
                    }
                }
            }catch(Exception ex)when(Unreadable(ex)){ /* retain the edition's reviewed occurrence index */ }
        }
        return result.ToArray();
    }
    static BookSection[] EditionRanges(CourseMaterialSectionsResult structure,LibraryOccurrence[] occurrences,int count)
    {
        var byId=occurrences.ToDictionary(o=>o.Id);
        var sections=new List<(CourseMaterialLectureSection Lecture,int First,int Last)>();
        foreach(var l in structure.Lectures){
            var tagged=l.QuestionIds.Where(byId.ContainsKey).Select(id=>byId[id]).OrderBy(o=>o.RangeStart).ToArray();
            if(tagged.Length>0)sections.Add((l,tagged[0].RangeStart,tagged[^1].RangeEnd));
        }
        if(sections.Count==0 || sections.Zip(sections.Skip(1)).Any(p=>p.Second.First<p.First.Last))return [];
        return sections.Select((x,i)=>new BookSection(i==0?0:x.First,i+1==sections.Count?count:sections[i+1].First,x.Lecture.Sequence,x.Lecture.Title)).ToArray();
    }
    public async Task<object> Candidates(string bookId,string moduleId,string questionId,string? q,int page,CancellationToken ct)
    {
        Guard.That(page is >=1 and <=10000 && (q?.Length??0)<=120,"候选筛选无效");
        var doc=await Open(bookId,ct);
        var module=doc.Lectures.SelectMany(l=>l.Modules).FirstOrDefault(m=>m.Id==moduleId)??throw new ApiException(404,"模块不存在");
        var current=module.Questions.FirstOrDefault(i=>i.Id==questionId)??throw new ApiException(404,"原题不属于该模块");
        var occupied=module.Questions.Select(i=>i.Id).ToHashSet();
        var bank=await Bank(ct);
        var topics=bank.FirstOrDefault(i=>i.Question.Id==current.Id)?.KnowledgePoints??LibraryClassification.Knowledge(doc.Book.Subject,module.Title+" "+current.Text);
        var items=bank.Where(x=>!occupied.Contains(x.Question.Id) && (doc.Book.Subject==""||doc.Book.Subject==x.Question.Subject) &&
            (string.IsNullOrWhiteSpace(q)||(x.Question.Text+" "+x.Question.SourceTitle+" "+string.Join(' ',x.KnowledgePoints)).Contains(q.Trim(),StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x=>x.KnowledgePoints.Intersect(topics).Count()).ThenByDescending(x=>doc.Book.Grade!=""&&doc.Book.Grade==x.Question.Grade).ThenBy(x=>x.Question.Id).ToArray();
        return new{items=items.Skip((page-1)*PageSize).Take(PageSize).Select(BankQuestion),total=items.Length,page,pageSize=PageSize};
    }
    public async Task<object> Original(string id,CancellationToken ct)
    {
        var s=await Allowed(id,ct);var key=s.Key;
        if(s.Draft is {} d){
            var path=Path.Combine(research.Dir(d.Owner,d.Id),"original"+Path.GetExtension(d.FileName).ToLowerInvariant());
            Guard.That(d.FileName!=""&&File.Exists(path),"暂无原件",404);
            key="module-library/original/"+d.Owner.ToString("N")+"/"+d.Id.ToString("N")+"/"+d.Revision;
            await using var stream=File.OpenRead(path);await objects.Put(key,stream,TeacherOriginals.ContentType(Path.GetExtension(s.File).ToLowerInvariant()),ct);
        }
        var type=TeacherOriginals.ContentType(Path.GetExtension(s.File).ToLowerInvariant());
        return await GrantSource(s,key,type,s.File);
    }

    public static void Map(WebApplication app)
    {
        var group=app.MapGroup("/api/module-library").AddEndpointFilter(async (ctx,next)=>{
            ctx.HttpContext.Response.Headers.CacheControl="private, no-store";return await next(ctx);});
        group.MapGet("/books",(string? q,string? category,string? subject,string? grade,string? region,string? classType,int? page,ModuleLibrary lib,CancellationToken ct)=>lib.Books(q,category,subject,grade,region,page??1,ct,classType));
        group.MapGet("/books/{id}",(string id,ModuleLibrary lib,CancellationToken ct)=>lib.Open(id,ct));
        group.MapGet("/books/{id}/original",async (string id,bool? preview,ModuleLibrary lib,CancellationToken ct)=>preview==true?await lib.SourcePreview(id,ct):await lib.Original(id,ct));
        group.MapGet("/books/{id}/images",(string id,string moduleId,string questionId,string revision,ModuleLibrary lib,CancellationToken ct)=>lib.Images(id,moduleId,questionId,revision,ct));
        group.MapGet("/candidates",(string bookId,string moduleId,string questionId,string? q,int? page,ModuleLibrary lib,CancellationToken ct)=>lib.Candidates(bookId,moduleId,questionId,q,page??1,ct));
    }
}
