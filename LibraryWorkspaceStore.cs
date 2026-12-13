using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
namespace Siyue;

public sealed record LibraryLabels(int Revision,Dictionary<string,string[]> Tags,string[] KnowledgePoints,Guid? UpdatedBy=null,DateTimeOffset? UpdatedAt=null);
public sealed record LibraryArchiveSource(string Id,string Title,string FileName,string ObjectKey,string Sha256,long Bytes,string[] Aliases,Dictionary<string,string[]> SuggestedTags);
public sealed record LibraryCoursePlan(string KnowledgePoint,int Count);
public sealed record LibraryDraftSlot(Guid Id,string KnowledgePoint,BankSelection? Question);
public sealed record LibraryDraft(Guid Id,int Revision,string Title,string Date,LibraryCoursePlan[] Plan,Dictionary<string,string[]> Filters,string? SourceId,LibraryDraftSlot[] Slots,DateTimeOffset? UpdatedAt=null);
public sealed record LibraryCustomQuestion(Guid Id,int Revision,string Text,string Answer,string[] KnowledgePoints,Dictionary<string,string[]> Tags,string Source,string SourceKey,string SourceHash,string BlocksJson,bool Confirmed,DateTimeOffset CreatedAt,string? ImageKey=null,string? ImageMime=null);
public sealed record LibraryCustomInput(Guid RequestId,string Text,string Answer,string[] KnowledgePoints,Dictionary<string,string[]> Tags,string Source,string? ImageBase64=null);
public sealed record LibrarySuggestInput(LibraryCoursePlan[] Plan,Dictionary<string,string[]> Filters,string? SourceId,string[]? Exclude=null);
public sealed record LibraryArchiveStatus(string SourceId,Guid MaterialId,Guid EditionId,string State,int CandidateCount,int BoundaryReviewCount,string Note);
public sealed record LibraryWorkspaceQuestion(MaterialBankEntry Question,Dictionary<string,string[]> Tags,string[] KnowledgePoints);
public sealed record LibraryWorkspaceSource(string Id,string Title,string FileName,string Kind,string OpenRoute,int QuestionCount,Dictionary<string,string[]> Tags,string[] KnowledgePoints,int LabelRevision,bool OriginalAvailable,string ClassificationBasis,string[]? Locations=null,string? ProcessingState=null,int CandidateCount=0,int BoundaryReviewCount=0);

// Atomic per-record JSON documents reuse the established local object store and cross-process lock.
// Student/class/lecture rows and source question snapshots remain owned by the original services.
public sealed class LibraryWorkspaceStore(IConfiguration config) {
    public string Root=>Path.Combine(config["Storage:Directory"]??".local/objects",".library-workspace");
    public static string Hash(string value)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    string PathFor(string name){Guard.That(Regex.IsMatch(name,@"^[a-zA-Z0-9/_-]+$"),"记录编号无效");return Path.Combine(Root,name+".json");}
    public async Task<T> Read<T>(string name,T fallback,CancellationToken ct){var path=PathFor(name);return File.Exists(path)?JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path,ct),Json.Options)??throw new IOException("题库记录无法读取"):fallback;}
    public async Task<T> Update<T>(string name,T fallback,Func<T,T> update,CancellationToken ct){
        var path=PathFor(name);var dir=Path.GetDirectoryName(path)!;Directory.CreateDirectory(dir);
        await using var held=await ResearchStore.Lock(dir,Path.GetFileName(path)+".lock",ct);
        var next=update(await Read(name,fallback,ct));var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{await File.WriteAllTextAsync(temp,Json.Write(next),ct);File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}return next;
    }
    public async Task<T[]> List<T>(string folder,CancellationToken ct){var dir=Path.GetDirectoryName(PathFor(folder+"/placeholder"))!;if(!Directory.Exists(dir))return [];var values=new List<T>();foreach(var p in Directory.EnumerateFiles(dir,"*.json")){ct.ThrowIfCancellationRequested();values.Add(JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(p,ct),Json.Options)??throw new IOException("题库记录无法读取"));}return values.ToArray();}
    public Task<LibraryArchiveSource[]> Archives(CancellationToken ct)=>Read("archive-index",Array.Empty<LibraryArchiveSource>(),ct);
    public Task<LibraryLabels> Labels(string id,CancellationToken ct)=>Read("labels/"+Hash(id),new LibraryLabels(0,[],[]),ct);
    public Task<LibraryCustomQuestion[]> Custom(Guid staff,CancellationToken ct)=>List<LibraryCustomQuestion>("custom/"+staff.ToString("N"),ct);
}

public static class LibraryClassification {
    public static readonly Dictionary<string,string> Dimensions=new(){["region"]="地区",["year"]="年度",["edition"]="教材版本",["subject"]="学科",["grade"]="年级",["term"]="上下学期",["season"]="春暑秋寒",["classType"]="班型",["progress"]="学校进度",["duration"]="教学进度方案"};
    public static Dictionary<string,string[]> Validate(Dictionary<string,string[]>? values){Guard.That(values!=null&&values.Count<=Dimensions.Count,"分类格式无效");var clean=new Dictionary<string,string[]>();foreach(var (key,list) in values!){Guard.That(Dimensions.ContainsKey(key)&&list!=null&&list.Length<=20,"分类维度无效");Guard.That(list!.All(s=>s!=null&&s.Trim().Length is >0 and <=60),"分类值过长或为空");clean[key]=list.Select(s=>s.Trim()).Distinct().ToArray();}return clean;}
    public static Dictionary<string,string[]> Infer(string name,string context="") {
        var result=new Dictionary<string,string[]>();
        void Match(string key,string pattern,Func<string,string>? map=null){foreach(var input in new[]{name,context}){var values=Regex.Matches(input,pattern).Select(m=>map==null?m.Value:map(m.Value)).Distinct().ToArray();if(values.Length>0){result[key]=values;break;}}}
        Match("region","济南|广州|苏州|西安|南京|佛山");Match("year",@"(?<!\d)20\d{2}(?!\d)");
        Match("edition","人教|苏教|北师大|沪教|浙教|鲁教|外研|译林",s=>s+"版");
        Match("subject","数学|语文|英语|物理|化学|生物|历史|地理|道德与法治|政治|科学");
        Match("grade","初一|初二|初三|高一|高二|高三|[一二三四五六七八九]年级",s=>s switch{"七年级"=>"初一","八年级"=>"初二","九年级"=>"初三",_=>s});
        Match("term","上学期|下学期|上册|下册",s=>s.StartsWith("上")?"上学期":"下学期");
        Match("season","春季|暑假|秋季|寒假|春(?=上|下|培优|班|·)|秋(?=上|下|培优|班|·)",s=>s=="春"?"春季":s=="秋"?"秋季":s);
        Match("classType",@"S\+|A\+|(?<![A-Za-z])S(?![A-Za-z+])|(?<![A-Za-z])A(?![A-Za-z+])|超A|推荐生|自招|培优|超常");
        // School progress and duration cannot be inferred from an upload date, lecture number, or folder age.
        return result;
    }
    public static bool Matches(Dictionary<string,string[]> tags,Dictionary<string,string[]> filters)=>filters.All(f=>f.Value.Length==0||tags.TryGetValue(f.Key,out var actual)&&actual.Any(f.Value.Contains));
    public static Dictionary<string,string[]> Merge(Dictionary<string,string[]> suggestions,Dictionary<string,string[]> confirmed){var copy=new Dictionary<string,string[]>(suggestions);foreach(var p in confirmed)copy[p.Key]=p.Value;return copy;}
    static readonly Lazy<Dictionary<string,Dictionary<string,string[]>>> Rules=new(()=>{using var s=typeof(LibraryClassification).Assembly.GetManifestResourceStream("Siyue.LibraryKnowledgeRules.json")!;return JsonSerializer.Deserialize<Dictionary<string,Dictionary<string,string[]>>>(s,Json.Options)??[];});
    public static string[] Knowledge(string subject,string text,IEnumerable<string>? existing=null){var result=new List<string>(existing??[]);if(Rules.Value.TryGetValue(subject,out var rules))foreach(var (name,keywords) in rules)if(keywords.Any(k=>k.Length>=2&&text.Contains(k,StringComparison.OrdinalIgnoreCase)))result.Add(name);return result.Where(s=>!string.IsNullOrWhiteSpace(s)&&s!="待标注知识模块").Distinct().Take(30).ToArray();}
}
