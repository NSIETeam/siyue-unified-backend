using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

/// <summary>Folder snapshots and claim-scoped, unpublished marking results.</summary>
public static class AssessmentJobs
{
    internal const string WorkKind = "assessment-mark";
    const int MaxImage = 6 * 1024 * 1024, MaxSnapshot = 64 * 1024 * 1024, MaxResult = 8 * 1024 * 1024;
    static readonly string[] Roles = ["original", "student", "answer"];
    static readonly Regex SafeId = new("^[A-Za-z0-9_-]{1,120}$", RegexOptions.CultureInvariant);
    sealed record PaperRow(string Id);
    sealed record Page(string Name, string Hash, int Size);
    sealed record Manifest(Guid Staff, string Paper, string Fingerprint, Page[] Pages);
    sealed record Snapshot(Manifest Manifest, Dictionary<string, byte[]> Bytes);

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/assessments/{id}/mark", (string id, Data db, Access access, IObjects objects, IConfiguration config, CancellationToken ct) =>
            Request(id, false, db, access, objects, config, null, ct));
        app.MapPost("/api/v1/assessments/{id}/mark", (string id, Data db, Access access, IObjects objects, IConfiguration config, LearningModelSettings models, CancellationToken ct) =>
            Request(id, true, db, access, objects, config, models, ct));
    }

    static void Enabled(IConfiguration config)
    {
        Guard.That(config.GetValue<bool>("Assessment:Enabled") && config.GetValue<bool>("Assessment:MarkingEnabled"),
            "后台判题未启用", 503);
        var runner = config["Diagnostics:Runner"]; var papers = config["Diagnostics:Papers"];
        Guard.That(!string.IsNullOrWhiteSpace(runner) && Path.IsPathFullyQualified(runner) && File.Exists(runner)
            && !string.IsNullOrWhiteSpace(papers) && Path.IsPathFullyQualified(papers) && Directory.Exists(papers), "后台判题配置不可用", 503);
    }

    static async Task<object> Request(string id, bool start, Data db, Access access, IObjects objects,
        IConfiguration config, LearningModelSettings? models, CancellationToken ct)
    {
        Enabled(config);
        var actor = access.User;
        Guard.That(actor.Role is "teacher" or "admin", "需要教师账号", 403);
        Guard.That(SafeId.IsMatch(id), "试卷编号无效");
        Guard.That(db.Database.IsNpgsql(), "诊断联动需使用统一 PostgreSQL 库", 503);
        var staff = actor.Id.ToString("D");
        var rows = await db.Database.SqlQuery<PaperRow>($"SELECT id AS \"Id\" FROM diagnostics.paper WHERE id={id} AND staff={staff}").ToListAsync(ct);
        Guard.That(rows.Count == 1, "未找到试卷", 404);
        var snapshot = await Capture(config["Diagnostics:Papers"]!, actor.Id, id, ct);
        if (snapshot == null) {
            if (start) throw new ApiException(400, "请先上传原卷、学生作答和标准答案图片。");
            return new { status = "idle" };
        }
        var jobId = JobId(snapshot.Manifest);
        var job = await db.Work.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId && x.Kind == WorkKind, ct);
        if (start && job == null) {
            Guard.That(await models!.ResolveMiMo(ct) != null, "共享 MiMo 暂不可用", 503);
            // Every key is derived from the immutable snapshot. Publish the DB work only after all objects exist.
            foreach (var (name, bytes) in snapshot.Bytes)
                await Put(objects, Prefix(jobId) + "/input/" + name, bytes, "application/octet-stream", ct);
            await Put(objects, Prefix(jobId) + "/input.json", JsonSerializer.SerializeToUtf8Bytes(snapshot.Manifest), "application/json", ct);
            var created = new WorkItem { Id = jobId, Kind = WorkKind, EntityId = EntityId(actor.Id, id) };
            db.Work.Add(created);
            try { await db.SaveChangesAsync(ct); job = created; }
            catch (DbUpdateException) {
                db.Entry(created).State = EntityState.Detached;
                job = await db.Work.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId && x.Kind == WorkKind, ct);
                if (job == null) throw;
            }
        } else if (start && job?.State == "failed") {
            Guard.That(await models!.ResolveMiMo(ct) != null, "共享 MiMo 暂不可用", 503);
            await db.Work.Where(x => x.Id == jobId && x.Kind == WorkKind && x.State == "failed")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "queued").SetProperty(x => x.Error, (string?)null)
                    .SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), ct);
            job = await db.Work.AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
        }
        if (job == null) return new { status = "idle", fingerprint = snapshot.Manifest.Fingerprint };
        if (job.State == "done") {
            Guard.That(!string.IsNullOrEmpty(job.Claim), "判题结果不可用，请联系管理员", 503);
            try {
                var bytes = await Read(objects, ResultKey(job.Id, job.Claim!), MaxResult, ct);
                var result = JsonNode.Parse(bytes) as JsonObject;
                Guard.That(result?["status"]?.GetValue<string>() == "done" && result["items"] is JsonArray, "判题结果不可用，请联系管理员", 503);
                result!["fingerprint"] = snapshot.Manifest.Fingerprint;
                return result;
            } catch (Exception e) when (e is IOException or JsonException or Amazon.S3.AmazonS3Exception) {
                throw new ApiException(503, "判题结果不可用，请联系管理员");
            }
        }
        return job.State == "failed"
            ? new { status = "failed", fingerprint = snapshot.Manifest.Fingerprint, message = "判题未完成，可重试。" }
            : new { status = "running", fingerprint = snapshot.Manifest.Fingerprint, message = "判题任务正在等待或处理。" };
    }

    // Shared with Python's fcntl.flock upload exclusion. Refuse platforms without flock.
    [DllImport("libc", SetLastError = true)] static extern int flock(int fd, int operation);
    static async Task<Snapshot?> Capture(string root, Guid staff, string id, CancellationToken ct)
    {
        Guard.That(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "当前系统不支持卷面锁", 503);
        var staffDir = Path.Combine(root, staff.ToString("D")); var folder = Path.Combine(staffDir, id);
        if (!Directory.Exists(folder)) return null;
        Guard.That(!IsLink(new DirectoryInfo(staffDir)) && !IsLink(new DirectoryInfo(folder)), "卷面目录无效", 409);
        var lockPath = Path.Combine(folder, "auto.lock");
        Guard.That(!IsLink(new FileInfo(lockPath)), "卷面锁无效", 409);
        FileStream fileLock;
        try { fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite); }
        catch (IOException) { throw new ApiException(409, "卷面正在修改或判题，请稍后重试"); }
        using var ownedLock = fileLock;
        if (flock(fileLock.SafeFileHandle.DangerousGetHandle().ToInt32(), 2 | 4) != 0)
            throw new ApiException(409, "卷面正在修改或判题，请稍后重试");
        try {
            var bytes = new Dictionary<string, byte[]>(); var pages = new List<Page>(); int total = 0;
            foreach (var role in Roles) {
                var missing = false;
                for (var page = 1; page <= 60; page++) {
                    var jpg = Path.Combine(folder, $"{role}-{page}.jpg"); var png = Path.Combine(folder, $"{role}-{page}.png");
                    var pdf = Path.Combine(folder, $"{role}-{page}.pdf");
                    Guard.That(!File.Exists(pdf), "自动判题暂不支持 PDF 卷面，请上传图片。", 400);
                    var path = File.Exists(jpg) ? jpg : File.Exists(png) ? png : null;
                    if (path == null) { missing = true; continue; }
                    Guard.That(!missing, "卷面页码不连续，请重新上传。", 400);
                    Guard.That(!IsLink(new FileInfo(path)), "卷面图片无效", 409);
                    var info = new FileInfo(path);
                    Guard.That(info.Length is > 0 and <= MaxImage && total + info.Length <= MaxSnapshot, "卷面图片过大", 400);
                    var data = await File.ReadAllBytesAsync(path, ct);
                    Guard.That(data.Length == info.Length && data.Length > 0, "卷面图片已变化，请重试", 409);
                    total += data.Length; var name = Path.GetFileName(path);
                    pages.Add(new(name, Convert.ToHexStringLower(SHA256.HashData(data)), data.Length)); bytes.Add(name, data);
                }
                if (missing && !pages.Any(p => p.Name.StartsWith(role + "-", StringComparison.Ordinal))) return null;
            }
            var digest = Fingerprint(staff, id, pages);
            return new(new Manifest(staff, id, digest, pages.ToArray()), bytes);
        } finally { flock(fileLock.SafeFileHandle.DangerousGetHandle().ToInt32(), 8); }
    }
    static string Fingerprint(Guid staff, string id, IEnumerable<Page> pages) =>
        Secrets.Hash(JsonSerializer.Serialize(new { version = 1, staff, id, pages }));
    static bool IsLink(FileSystemInfo path) => path.LinkTarget != null;
    static Guid EntityId(Guid staff, string id) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"assessment-paper-v1:{staff:D}:{id}"))[..16]);
    static Guid JobId(Manifest snapshot) => new(Convert.FromHexString(snapshot.Fingerprint)[..16]);
    static string Prefix(Guid id) => $"assessment-jobs/{id:N}";
    static string ResultKey(Guid id, string claim) => $"{Prefix(id)}/results/{Secrets.Hash(claim)}.json";
    static async Task Put(IObjects objects, string key, byte[] bytes, string contentType, CancellationToken ct)
    { await using var stream = new MemoryStream(bytes, false); await objects.Put(key, stream, contentType, ct); }
    static async Task<byte[]> Read(IObjects objects, string key, int max, CancellationToken ct)
    {
        await using var stream = await objects.Get(key, ct); using var output = new MemoryStream(); var buffer = new byte[8192];
        while (true) { var n = await stream.ReadAsync(buffer, ct); if (n == 0) return output.ToArray();
            if (output.Length + n > max) throw new IOException("object too large"); output.Write(buffer, 0, n); }
    }

    internal static async Task Execute(Guid id, string claim, Data db, IObjects objects, LearningModelSettings models, IConfiguration config, CancellationToken ct)
    {
        Enabled(config);
        var raw = await Read(objects, Prefix(id) + "/input.json", 64 * 1024, ct);
        var manifest = JsonSerializer.Deserialize<Manifest>(raw) ?? throw new InvalidOperationException("任务快照无效");
        if (manifest.Pages == null || manifest.Pages.Length is < 3 or > 180 || !SafeId.IsMatch(manifest.Paper ?? "")
            || manifest.Pages.Any(p => p == null) || manifest.Fingerprint != Fingerprint(manifest.Staff, manifest.Paper!, manifest.Pages) || JobId(manifest) != id)
            throw new InvalidOperationException("任务快照无效");
        var model = await models.ResolveMiMo(ct) ?? throw new InvalidOperationException("共享 MiMo 暂不可用");
        var folder = Path.Combine(Path.GetTempPath(), "siyue-assessment-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) throw new InvalidOperationException("当前系统不支持卷面锁");
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try {
            foreach (var page in manifest.Pages) {
                if (page == null || !Regex.IsMatch(page.Name ?? "", "^(original|student|answer)-([1-9]|[1-5][0-9]|60)\\.(jpg|png)$") || page.Size is <= 0 or > MaxImage)
                    throw new InvalidOperationException("任务快照无效");
                var image = await Read(objects, Prefix(id) + "/input/" + page.Name, MaxImage, ct);
                if (image.Length != page.Size || Convert.ToHexStringLower(SHA256.HashData(image)) != page.Hash)
                    throw new InvalidOperationException("任务快照校验失败");
                await File.WriteAllBytesAsync(Path.Combine(folder, page.Name!), image, ct);
            }
            var modelInput = new { baseUrl = model["LearningAi:Endpoint"], model = model["LearningAi:Model"],
                apiKey = model["LearningAi:ApiKey"], timeout = model.GetValue("LearningAi:TimeoutSeconds", 45) };
            var result = await new MarkingRunner(config).RunAsync(folder, modelInput, null, ct);
            // The object is private to this claim. GET reads it only after the fenced DB transition to done.
            var held = await db.Work.AsNoTracking().AnyAsync(x => x.Id == id && x.Kind == WorkKind && x.State == "running" && x.Claim == claim && x.LeaseUntil > Clock.Now, ct);
            if (!held) throw new InvalidOperationException("判题租约已失效");
            await Put(objects, ResultKey(id, claim), JsonSerializer.SerializeToUtf8Bytes(result), "application/json", ct);
        } finally { try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
