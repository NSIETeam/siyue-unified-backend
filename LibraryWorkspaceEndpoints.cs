using System.Text.Json;
namespace Siyue;
public sealed record LibraryRevisionInput(int Revision);
public sealed record LibraryExportInput(int Revision,Guid RequestId);
public static class LibraryWorkspaceEndpoints {
    static Dictionary<string,string[]> Filters(string? raw){try{return string.IsNullOrWhiteSpace(raw)?[]:Json.Read<Dictionary<string,string[]>>(raw);}catch(JsonException){throw new ApiException(400,"筛选格式无效");}}
    public static void MapLibraryWorkspace(this WebApplication app){
        app.MapPost("/api/library-workspace/archive-import",LibraryArchiveImports.Import);
        app.MapGet("/api/library-workspace/custom/{id:guid}/image",async(Guid id,Access a,LibraryWorkspaceStore store,Files files,CancellationToken ct)=>{var q=(await store.Custom(a.User.Id,ct)).SingleOrDefault(q=>q.Id==id)??throw new ApiException(404,"自供题不存在");Guard.That(q.ImageKey!=null,"本题没有原图",404);return new{url=await files.Grant(q.ImageKey!,q.ImageMime!,"自供题原图",staffId:a.User.Id)};});
        app.MapGet("/api/library-workspace/catalog",(string? q,string? filters,int? page,LibraryWorkspace ws,CancellationToken ct)=>ws.Catalog(q,Filters(filters),page??1,ct));
        app.MapGet("/api/library-workspace/questions",(string? q,string? knowledge,string? source,string? filters,int? page,LibraryWorkspace ws,CancellationToken ct)=>ws.Search(q,knowledge,source,Filters(filters),page??1,ct));
        app.MapPost("/api/library-workspace/suggest",(LibrarySuggestInput input,LibraryWorkspace ws,CancellationToken ct)=>ws.Suggest(input,ct));
        app.MapGet("/api/library-workspace/source",async(string id,LibraryWorkspace ws,CancellationToken ct)=>(await ws.Sources(ct)).SingleOrDefault(s=>s.Id==id)??throw new ApiException(404,"讲义不存在"));
        app.MapGet("/api/library-workspace/source-file",(string id,LibraryWorkspace ws,CancellationToken ct)=>ws.SourceFile(id,ct));
        app.MapPut("/api/library-workspace/labels",(string id,LibraryLabels input,LibraryWorkspace ws,CancellationToken ct)=>ws.SaveLabels(id,input,ct));
        app.MapGet("/api/library-workspace/drafts",(LibraryWorkspace ws,CancellationToken ct)=>ws.Drafts(ct));
        app.MapGet("/api/library-workspace/drafts/{id:guid}/questions",async(Guid id,LibraryWorkspace ws,MaterialQuestionBank bank,CancellationToken ct)=>{var draft=await ws.Draft(id,ct);var ids=draft.Slots.Where(s=>s.Question!=null).Select(s=>s.Question!.Id).ToHashSet();return (await bank.Entries(ct)).Where(q=>ids.Contains(q.Id));});
        app.MapGet("/api/library-workspace/drafts/{id:guid}",(Guid id,LibraryWorkspace ws,CancellationToken ct)=>ws.Draft(id,ct));
        app.MapPut("/api/library-workspace/drafts/{id:guid}",(Guid id,LibraryDraft input,LibraryWorkspace ws,CancellationToken ct)=>ws.SaveDraft(id,input,ct));
        app.MapPost("/api/library-workspace/drafts/{id:guid}/export",(Guid id,LibraryExportInput input,LibraryWorkspace ws,CancellationToken ct)=>ws.Export(id,input.Revision,input.RequestId,ct));
        app.MapGet("/api/library-workspace/custom",(Access a,LibraryWorkspaceStore store,CancellationToken ct)=>{Guard.That(a.User.Role is "teacher" or "admin","需要教师身份",403);return store.Custom(a.User.Id,ct);});
        app.MapGet("/api/library-workspace/custom/{id:guid}/question",async(Guid id,LibraryWorkspace ws,CancellationToken ct)=>(await ws.Questions(ct)).SingleOrDefault(q=>q.Question.Id=="t:"+id)??throw new ApiException(404,"自供题未确认或无权访问"));
        app.MapPost("/api/library-workspace/custom",(LibraryCustomInput input,LibraryWorkspace ws,CancellationToken ct)=>ws.Custom(input,ct));
        // Human confirmation is deliberately absent from the AutomationCatalog/MCP write tools.
        app.MapPost("/api/library-workspace/custom/{id:guid}/confirm",(Guid id,LibraryRevisionInput input,LibraryWorkspace ws,CancellationToken ct)=>ws.ConfirmCustom(id,input.Revision,ct));
        app.MapPost("/api/library-workspace/mcp",Mcp);
    }
    static readonly (string Name,string Description,bool Write)[] ToolNames=[("library_catalog","按分类查找当前账号可见的讲义原稿",false),("library_questions","按知识点、学科、年级、地区、班型严格检索已校对题目",false),("library_drafts","列出当前账号保存的组题方案",false),("library_suggest","按知识点计划生成候选题位；不足保留空位，不放宽筛选",false),("library_save_draft","保存当前账号的组题草稿，必须带原 revision；不打印、不发布",true),("library_custom_question","提交当前账号自供题草稿；必须回网页人工确认后才能组题",true)];
    static object Schema(string name){
        var props=new Dictionary<string,object>();var required=new List<string>();
        void P(string key,string type,bool need=false){props[key]=type=="array"?new{type,items=(object)new{type="object"}}:new{type};if(need)required.Add(key);}
        if(name is "library_catalog" or "library_questions"){P("q","string");P("filters","object");P("page","integer");if(name=="library_questions"){P("knowledge","string");P("source","string");}}
        if(name=="library_suggest"){props["plan"]=new{type="array",items=new{type="object",properties=new{knowledgePoint=new{type="string"},count=new{type="integer",minimum=1,maximum=50}},required=new[]{"knowledgePoint","count"}}};required.Add("plan");P("filters","object",true);P("sourceId","string");props["exclude"]=new{type="array",items=new{type="string"}};}
        if(name=="library_save_draft"){
            props["draft"]=JsonDocument.Parse("""
            {"type":"object","properties":{"id":{"type":"string","format":"uuid"},"revision":{"type":"integer","minimum":0,"description":"新建为0，修改使用读取到的revision"},"title":{"type":"string","maxLength":100},"date":{"type":"string","format":"date"},"plan":{"type":"array","items":{"type":"object","properties":{"knowledgePoint":{"type":"string"},"count":{"type":"integer","minimum":1,"maximum":50}},"required":["knowledgePoint","count"]}},"filters":{"type":"object","additionalProperties":{"type":"array","items":{"type":"string"}}},"sourceId":{"type":["string","null"]},"slots":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string","format":"uuid"},"knowledgePoint":{"type":"string"},"question":{"type":["object","null"],"properties":{"id":{"type":"string"},"revision":{"type":"string"}},"required":["id","revision"]}},"required":["id","knowledgePoint","question"]}}},"required":["id","revision","title","date","plan","filters","slots"]}
            """).RootElement.Clone();required.Add("draft");}
        if(props.ContainsKey("filters"))props["filters"]=new{type="object",description="独立分类：region地区/year年度/edition教材版本/subject学科/grade年级/term上下学期/season春暑秋寒/classType班型/progress学校进度/duration教学进度方案。值为字符串数组；缺失标签不匹配指定筛选。",additionalProperties=new{type="array",items=new{type="string"}}};
        if(name=="library_custom_question"){foreach(var k in new[]{"requestId","text","answer","source"})P(k,"string",true);P("tags","object",true);props["knowledgePoints"]=new{type="array",items=new{type="string"}};required.Add("knowledgePoints");}
        return new{type="object",properties=props,required,additionalProperties=false};
    }
    static async Task<IResult> Mcp(JsonElement body,HttpContext ctx,Access access,LibraryWorkspace ws,CancellationToken ct){
        try{return await McpCore(body,ctx,access,ws,ct);}
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException){
            JsonElement? id=body.ValueKind==JsonValueKind.Object&&body.TryGetProperty("id",out var rid)?rid.Clone():null;
            return Results.Json(new{jsonrpc="2.0",id,error=new{code=-32602,message="参数格式无效，请按工具定义填写"}});
        }
    }
    static async Task<IResult> McpCore(JsonElement body,HttpContext ctx,Access access,LibraryWorkspace ws,CancellationToken ct){
        var actor=access.User;Guard.That(actor.Role is "teacher" or "admin","需要教师身份",403);
        Guard.That(body.ValueKind==JsonValueKind.Object&&body.TryGetProperty("method",out _),"MCP请求格式错误");
        var id=body.TryGetProperty("id",out var requestId)?requestId.Clone():(JsonElement?)null;var method=body.GetProperty("method").GetString();
        if(method=="notifications/initialized")return Results.Accepted();
        object? result=null;
        if(method=="initialize")result=new{protocolVersion="2024-11-05",capabilities=new{tools=new{listChanged=false}},serverInfo=new{name="siyue-teaching-library",version="1.0.0"}};
        else if(method=="ping")result=new{};
        else if(method=="tools/list")result=new{tools=ToolNames.Where(t=>actor.Role=="admin"||t.Name!="library_catalog").Select(t=>new{name=t.Name,description=t.Description,inputSchema=Schema(t.Name),annotations=new{readOnlyHint=!t.Write,destructiveHint=false,openWorldHint=false}})};
        else if(method=="tools/call"){
            var p=body.GetProperty("params");var name=p.GetProperty("name").GetString();var tool=ToolNames.SingleOrDefault(t=>t.Name==name);Guard.That(tool.Name!=null,"未知题库工具",404);
            if(tool.Write&&ctx.Items["automationCredential"] is AutomationCredential credential)Guard.That(Json.Read<string[]>(credential.ScopesJson).Contains("library:write"),"凭证没有题库草稿写权限",403);
            if(name=="library_catalog")access.Admin();
            var args=p.TryGetProperty("arguments",out var arguments)?arguments:JsonSerializer.SerializeToElement(new{});
            T Read<T>()=>args.Deserialize<T>(Json.Options)??throw new ApiException(400,"参数无效");
            string? S(string key)=>args.TryGetProperty(key,out var value)?value.GetString():null;
            var filters=args.TryGetProperty("filters",out var fv)?fv.Deserialize<Dictionary<string,string[]>>(Json.Options)??[]:new Dictionary<string,string[]>();
            var page=args.TryGetProperty("page",out var pv)?pv.GetInt32():1;
            object value=name switch{
                "library_catalog"=>await ws.Catalog(S("q"),filters,page,ct),
                "library_questions"=>await ws.Search(S("q"),S("knowledge"),S("source"),filters,page,ct),
                "library_drafts"=>await ws.Drafts(ct),
                "library_suggest"=>await ws.Suggest(Read<LibrarySuggestInput>(),ct),
                "library_custom_question"=>await ws.Custom(Read<LibraryCustomInput>(),ct),
                "library_save_draft"=>await Save(args.GetProperty("draft").Deserialize<LibraryDraft>(Json.Options)??throw new ApiException(400,"方案无效")),
                _=>throw new ApiException(404,"未知题库工具")};
            async Task<LibraryDraft> Save(LibraryDraft d)=>await ws.SaveDraft(d.Id,d,ct);
            result=new{content=new[]{new{type="text",text=Json.Write(value)}},isError=false};
        }else return Results.Json(new{jsonrpc="2.0",id,error=new{code=-32601,message="Method not found"}});
        return Results.Json(new{jsonrpc="2.0",id,result});
    }
}
