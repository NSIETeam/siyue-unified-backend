using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.FileProviders;

namespace Siyue;

public sealed partial class SeasonalHandouts(IConfiguration config, ILogger<SeasonalHandouts>? logger = null)
{
    public sealed record PageImage(string Name, int Page);
    public sealed record Block(string Id, string ModuleId, string Role, string Label, string Excerpt, PageImage[] Images, string? ReviewText = null);
    public sealed record SourceModule(string Id, string Title, string Lecture, int No, int Page, string BookId, string[] BlockIds, Dictionary<string,int> Roles);
    public sealed record SourceSection(string Title, string Lecture, int No, int Page, string BookId);
    public sealed record BookLecture(int No, string Title, int Page);
    // 2026-12-13：书自带讲次表（讲次号、标题、印刷页），地区课位靠它从库里现组。
    public sealed record Book(string Id, string Title, int Grade, string Season, string Tier, string Region, int Year,
        BookLecture[]? Lectures = null);
    public sealed record OutlineModule(string Title, string Note, string? PreferredId, string? CardId = null);
    public sealed record Lecture(int No, string Title, string Origin, string SourceKind, string? BookId, OutlineModule[] Modules, string? ProgressUnitId = null);
    // 2026-12-13：加地区维度。Region 为 null 表示老的「年级-季节-班型」三段式大纲（等同通用）；
    // Fallback 表示本地区没有可用原稿，讲次暂用通用稿；SourceBook/SourceTitle 记录市课位取的是哪本书。
    public sealed record Plan(string Key, int Grade, string Season, string Tier, Lecture[] Lectures, string? EditionId = null,
        string? Region = null, bool Fallback = false, string? SourceBook = null, string? SourceTitle = null);
    public sealed record Catalog(int Schema, Dictionary<string,Book> Books, Dictionary<string,SourceModule> Modules,
        Dictionary<string,Block> Blocks, Plan[] Plans, Dictionary<string,int> Counts,
        Dictionary<string,SourceSection>? Sections = null);
    public sealed record Snapshot(int Revision, Plan Plan);
    public sealed record SavePlan(int Revision, Plan Plan);
    static readonly string[] Regions = ["济南","广州","通用"];
    const string GeneralRegion = "通用";
    static readonly Regex PlanKey = new("^[789]-[春寒秋暑]-(?:A|S[+]?)$", RegexOptions.CultureInvariant);
    // 四段式：地区-年级-季节-班型。地区只认这三个值（其余城市归「通用」）；班型是独立档，
    // 推荐生/自招/超A 不并进 S+（2026-12-13 教研确认）。
    // 五级锚点里只有这三段进 key：地区-年级-季节-班型。班型是独立档（推荐生/自招/超A 不是 S+ 的
    // 别名），裸「培优」单独一档；没有班型标注的原稿统一成「不分班型」，不再散在没人点得到的地方。
    static readonly Regex RegionPlanKey = new("^(?<region>济南|广州|通用)-(?<grade>[789])-(?<season>[春寒秋暑])-(?<tier>S[+]|S|A|超A|超B|自招|推荐生|推荐A|推荐B|推荐班|双周班|领航班|勤思|创新|培优班|不分班型)$", RegexOptions.CultureInvariant);
    static readonly Regex ImageName = new(@"^b[a-f0-9]{18}-m[0-9]+-r3-i[0-9]+-p[0-9]+[.]jpg$", RegexOptions.CultureInvariant);
    static readonly object[] WriteLocks = Enumerable.Range(0,64).Select(_ => new object()).ToArray();
    readonly SemaphoreSlim modelCapacity = new(3);
    readonly object importLock = new();
    Catalog? loaded;
    (DateTime Modified, long Size) currentFile;
    HashSet<string> knownImages = [];
    bool Enabled => config.GetValue("SeasonalHandouts:Enabled",false);

    string CatalogRoot
    {
        get {
            var root = config["SeasonalHandouts:Catalog"];
            Guard.That(Enabled && !string.IsNullOrWhiteSpace(root), "讲义尚未配置资料库", 503);
            return Path.GetFullPath(root);
        }
    }

    Catalog ReadCatalog()
    {
        var file = new FileInfo(Path.Combine(CatalogRoot, "catalog.json"));
        Guard.That(file.Exists, "请先导入历史讲义", 503);
        lock (importLock) {
            var stamp = (file.LastWriteTimeUtc, file.Length);
            if (loaded is not null && stamp == currentFile) return loaded;
            try {
                using var stream = file.OpenRead();
                var next = JsonSerializer.Deserialize<Catalog>(stream, Json.Options);
                Guard.That(next is {Schema:3} && next.Plans.Length == 36, "讲义资料库格式不匹配", 503);
                knownImages = next.Blocks.Values.SelectMany(b => b.Images.Select(i => i.Name)).ToHashSet(StringComparer.Ordinal);
                currentFile = stamp;
                return loaded = next;
            } catch (JsonException) {
                throw new ApiException(503, "讲义资料库读取失败");
            }
        }
    }

    Plan Seed(string key)
    {
        var catalog = ReadCatalog();
        if (PlanKey.IsMatch(key)) return catalog.Plans.Single(p => p.Key == key);
        return SeedRegion(key, catalog);
    }

    string DraftPath(Guid owner, string key)
    {
        var storage = config["Storage:Directory"] ?? Path.Combine(AppContext.BaseDirectory,"storage");
        var root = config["SeasonalHandouts:Drafts"] ?? Path.Combine(storage, "seasonal-outlines");
        return Path.Combine(Path.GetFullPath(root), owner.ToString("N"), key + ".json");
    }

    public Snapshot Outline(Guid owner, string key)
    {
        var seed = Seed(key);
        var file = DraftPath(owner,key);
        if (!File.Exists(file)) return new(0,seed);
        try {
            using var stream = File.OpenRead(file);
            return JsonSerializer.Deserialize<Snapshot>(stream,Json.Options)
                ?? throw new ApiException(500, "大纲保存文件为空");
        } catch (JsonException) { throw new ApiException(500, "大纲保存文件读取失败"); }
    }

    public Snapshot Save(Guid owner, string key, SavePlan input)
    {
        var seed = Seed(key);
        var plan = input.Plan;
        Guard.That(plan.Key == key && plan.Grade == seed.Grade && plan.Tier == seed.Tier && plan.Season == seed.Season
            && (plan.Region ?? "") == (seed.Region ?? ""),
            "大纲须保存到当前地区、年级、季节和班型");
        Guard.That(plan.Lectures.Length <= 40 && plan.Lectures.Select(l => l.No).Distinct().Count() == plan.Lectures.Length, "讲次重复或超过 40 讲");
        foreach (var lecture in plan.Lectures) ValidateLecture(lecture);
        if (HasCurriculum(plan)) ValidateCurriculumOutline(plan,ReadCurriculum());
        var file = DraftPath(owner,key);
        lock (WriteLocks[(file.GetHashCode() & int.MaxValue) % WriteLocks.Length]) {
            var current = Outline(owner,key);
            Guard.That(input.Revision == current.Revision, "大纲已有新版本，请刷新后合并修改", 409);
            var next = new Snapshot(current.Revision+1,plan);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(temp, JsonSerializer.Serialize(next,Json.Options));
                File.Move(temp,file,overwrite:true);
            } finally {
                if (File.Exists(temp)) File.Delete(temp);
            }
            return next;
        }
    }

    static void ValidateLecture(Lecture lecture)
    {
        Guard.That(lecture.No is >0 and <=99 && lecture.Title.Trim().Length is >0 and <=160 &&
            lecture.Origin.Length <=500 && lecture.Modules.Length <= 40, "讲次、标题或模块数超出范围");
        foreach (var module in lecture.Modules) {
            Guard.That(module.Title.Trim().Length is > 0 and <=160 && module.Note.Length <=500 &&
                (module.PreferredId?.Length ?? 0) <=80, "模块需要标题，备注不超过 500 字");
        }
    }

    public object Summary() {
        var catalog = ReadCatalog();
        // 课位由库里现状生成：通用 36 个 + 各城市实际有的班型。前端 key 一律四段式，
        // 三段式只留给历史链接；库里有但不该下发的班型不会出现在列表里。
        return new { catalog.Counts, plans = RegionalSlots(catalog), regions = Regions,
            tiers = TierOrder, curriculum = CurriculumOptions() };
    }

    public IResult Image(string name)
    {
        Guard.That(ImageName.IsMatch(name), "原页裁片不存在",404);
        ReadCatalog();
        lock (importLock)
            Guard.That(knownImages.Contains(name), "原页裁片不存在",404);
        var path = Path.Combine(CatalogRoot,"images",name);
        Guard.That(File.Exists(path), "原页裁片不存在",404);
        return Results.File(path,"image/jpeg");
    }

    public static void Map(WebApplication app, bool local = false)
    {
        if (!app.Configuration.GetValue("SeasonalHandouts:Enabled",false)) return;
        var group = app.MapGroup((local ? "/miniapp" : "") + "/api/v1/seasonal-handouts");
        Guid Owner(HttpContext ctx) {
            if (local) return Guid.Empty;
            var actor=ctx.RequestServices.GetRequiredService<Access>().User;
            Guard.That(actor.Role is "teacher" or "admin","需要教师账号",403);
            return actor.Id;
        }
        group.MapGet("/", (HttpContext ctx,SeasonalHandouts service) => { _=Owner(ctx); return service.Summary(); });
        group.MapGet("/outlines/{key}", (string key,HttpContext ctx,SeasonalHandouts service) => service.Outline(Owner(ctx),key));
        group.MapPut("/outlines/{key}", (string key,SavePlan input,HttpContext ctx,SeasonalHandouts service) => service.Save(Owner(ctx),key,input));
        group.MapGet("/images/{name}", (string name,HttpContext ctx,SeasonalHandouts service) => { _=Owner(ctx); return service.Image(name); });
        group.MapPost("/outlines/{key}/lectures/{no:int}", async (string key,int no,int revision,HttpContext ctx,
            SeasonalHandouts service,IHttpClientFactory clients,CancellationToken ct) => {
            var owner = Owner(ctx);
            var model = local ? app.Configuration : await ctx.RequestServices.GetRequiredService<LearningModelSettings>().Resolve();
            return await service.Generate(owner,key,no,revision,model,clients,ct);
        });
    }

    public static async Task RunLocal(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var port = builder.Configuration.GetValue("SeasonalHandouts:Port",8769);
        var origin = $"http://127.0.0.1:{port}";
        builder.WebHost.ConfigureKestrel(server => {
            server.Listen(IPAddress.Loopback,port);
            server.Limits.MaxRequestBodySize = 1_000_000;
        });
        builder.Services.AddSingleton<SeasonalHandouts>();
        builder.Services.AddHttpClient("learning-ai").ConfigurePrimaryHttpMessageHandler(ExternalModelClient.Handler).RemoveAllLoggers();
        builder.Services.ConfigureHttpJsonOptions(o => {
            o.SerializerOptions.RespectRequiredConstructorParameters = true;
            o.SerializerOptions.RespectNullableAnnotations = true;
        });
        var app = builder.Build();
        app.UseExceptionHandler(errors => errors.Run(async ctx => {
            var error = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
            ctx.Response.StatusCode = error is ApiException api ? api.Status : 500;
            await ctx.Response.WriteAsJsonAsync(new { error = error is ApiException safe ? safe.Message : "讲义服务请求失败" });
        }));
        app.Use(async (ctx,next)=>{
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' blob:; style-src 'self'; object-src 'none'; frame-ancestors 'none'";
            if (ctx.Request.Host.Value != $"127.0.0.1:{port}" ||
                (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && ctx.Request.Headers.Origin != origin)) {
                ctx.Response.StatusCode = 403;
                return;
            }
            await next(ctx);
        });
        var ui = app.Configuration["SeasonalHandouts:Ui"];
        Guard.That(!string.IsNullOrEmpty(ui),"请通过本地讲义启动脚本打开");
        app.UseStaticFiles(new StaticFileOptions { FileProvider=new PhysicalFileProvider(Path.GetFullPath(ui)), RequestPath="/seasonal" });
        app.MapGet("/", () => Results.Redirect("/seasonal/index.html"));
        Map(app,local:true);
        await app.RunAsync();
    }
}
