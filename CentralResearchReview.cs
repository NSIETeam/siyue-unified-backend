using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

public sealed class CentralResearchSetting : Entity
{
    public Guid? DirectorStaffId { get; set; }
}

public sealed class ReviewSubmission : Entity
{
    public string Kind { get; set; } = "";
    public Guid TargetId { get; set; }
    public Guid UploaderId { get; set; }
    public string SourceSha256 { get; set; } = "";
    public string State { get; set; } = "pending";
    public int Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = Clock.Now;
    public Guid? ReviewerId { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? Note { get; set; }
    public string SharedMatchJson { get; set; } = "null";
}

public sealed record ResearchReviewState(Guid Id, string State, int Revision, Guid UploaderId, Guid? ReviewerId,
    string? ReviewerName, DateTimeOffset CreatedAt, DateTimeOffset? ReviewedAt, string? Note, JsonElement? SharedMatch);
public sealed record ResearchReviewItem(Guid Id, string Kind, Guid TargetId, string FileName, Guid UploaderId, string UploaderName,
    Guid CourseId, string CourseName, Guid? ClassId, string? ClassName, string State, int Revision, DateTimeOffset CreatedAt,
    Guid? ReviewerId, string? ReviewerName, DateTimeOffset? ReviewedAt, string? Note, JsonElement? SharedMatch);
public sealed record ResearchDirectorInput(Guid? DirectorStaffId);
public sealed record ResearchDecisionInput(int Revision, string? Note = null);

public static class CentralResearchReview
{
    public static readonly Guid SettingId = new("4c64c8d5-7982-4357-a843-1b3e986ac356");
    public const string WaitingState = "awaiting-approval";
    public const string ReusedState = "library-reused";
    static readonly string[] States = ["pending", "approved", "rejected", "reused"];
    static Guid StableId(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value))[..16]);
    public static JsonElement? SharedMatch(ReviewSubmission? submission) => submission == null || submission.SharedMatchJson == "null"
        ? null : JsonSerializer.Deserialize<JsonElement>(submission.SharedMatchJson, Json.Options);

    public static ReviewSubmission Submit(string kind, Guid targetId, Guid uploaderId, string hash, object? sharedMatch, Data db, bool requireApproval = false)
    {
        Guard.That(kind is "book" or "handout", "审核资料类型无效");
        var submission = new ReviewSubmission { Id = StableId($"research-review:{kind}:{targetId}"), Kind = kind, TargetId = targetId,
            UploaderId = uploaderId, SourceSha256 = hash, State = sharedMatch == null ? requireApproval ? "pending" : "approved" : "reused", SharedMatchJson = Json.Write(sharedMatch),
            ReviewedAt = sharedMatch == null && !requireApproval ? Clock.Now : null,
            Note = sharedMatch == null && !requireApproval ? "上传后自动进入解析，无需人工审批；题目仍需校对。" : null };
        db.ReviewSubmissions.Add(submission);
        db.Audits.Add(new Audit { StaffId = uploaderId, Action = sharedMatch == null ? requireApproval ? "research.submit" : "research.auto-parse" : "research.shared-match", TargetId = submission.Id });
        if (submission.State == "approved") {
            var book = kind == "book" ? db.BookImports.Local.Single(b => b.Id == targetId) : null;
            if (book != null) book.State = "queued";
            else db.Handouts.Local.Single(h => h.Id == targetId).State = "queued";
            db.Work.Add(new WorkItem {
                Id = book != null && BookPageSplits.IsPageMode(book) ? BookPageSplits.PreviewJobId(book) : StableId("research-approved-work:" + submission.Id),
                Kind = book != null ? BookPageSplits.IsPageMode(book) ? "book-page-preview" : "book-auto" : "import", EntityId = targetId
            });
        }
        return submission;
    }

    static async Task<Guid?> Director(Data db, CancellationToken ct) => await db.CentralResearchSettings.AsNoTracking()
        .Where(s => s.Id == SettingId).Select(s => s.DirectorStaffId).SingleOrDefaultAsync(ct);
    public static async Task<bool> CanReview(Data db, Access access, CancellationToken ct) => await db.Staff.AnyAsync(s =>
        s.Id == access.User.Id && s.Enabled && s.Role == "admin", ct);
    static async Task ReviewerAccess(Data db, Access access, CancellationToken ct) => Guard.That(await CanReview(db, access, ct), "需要管理员权限审核全库资料", 403);
    static async Task ListAccess(Data db, Access access, CancellationToken ct) => Guard.That(access.User.Role == "admin" || await CanReview(db, access, ct), "无权查看教研审核队列", 403);
    static Task<string?> StaffName(Data db, Guid? id, CancellationToken ct) => id == null ? Task.FromResult<string?>(null)
        : db.Staff.IgnoreQueryFilters().AsNoTracking().Where(s => s.Id == id).Select(s => (string?)s.Name).SingleOrDefaultAsync(ct);

    public static async Task<ResearchReviewState?> State(string kind, Guid targetId, Data db, CancellationToken ct = default, Guid? viewer = null)
    {
        var row = await db.ReviewSubmissions.AsNoTracking().SingleOrDefaultAsync(s => s.Kind == kind && s.TargetId == targetId, ct);
        return row == null ? null : new(row.Id, row.State, row.Revision, row.UploaderId, row.ReviewerId, await StaffName(db, row.ReviewerId, ct), row.CreatedAt, row.ReviewedAt, row.Note, await VisibleMatch(row, viewer ?? row.UploaderId, db, ct));
    }

    static async Task<JsonElement?> VisibleMatch(ReviewSubmission row, Guid staffId, Data db, CancellationToken ct)
    {
        var match = SharedMatch(row);
        return match.HasValue && match.Value.TryGetProperty("courseId", out var value) && value.TryGetGuid(out var courseId)
            && await TeacherLibraryAccess.CanReadMatch(db, staffId,
                match.Value.TryGetProperty("kind", out var kind) ? kind.GetString() : null, courseId,
                match.Value.TryGetProperty("bookId", out var book) && book.TryGetGuid(out var id) ? id : Guid.Empty, ct) ? match : null;
    }

    // Existing pre-policy tasks have no review row and retain their original behavior.
    public static async Task RequireApproved(string kind, Guid targetId, Data db, CancellationToken ct = default)
    {
        var state = await db.ReviewSubmissions.AsNoTracking().Where(s => s.Kind == kind && s.TargetId == targetId).Select(s => s.State).SingleOrDefaultAsync(ct);
        Guard.That(state == null || state == "approved", state == "reused" ? "已有共享解析结果，请直接打开讲义库" : "讲义须经中央教研室审核通过后才能解析", 409);
    }

    static async Task<(ResearchReviewItem Item, string SourceKey)> Item(ReviewSubmission row, Data db, CancellationToken ct)
    {
        string name, key; Guid courseId; Guid? classId;
        if (row.Kind == "book") {
            var book = await db.BookImports.AsNoTracking().SingleOrDefaultAsync(b => b.Id == row.TargetId, ct) ?? throw new ApiException(404, "审核原稿不存在");
            name = book.FileName; key = book.OriginalKey; courseId = book.CourseId; classId = book.ClassId;
        } else {
            var h = await db.Handouts.AsNoTracking().SingleOrDefaultAsync(h => h.Id == row.TargetId, ct) ?? throw new ApiException(404, "审核原稿不存在");
            var l = await db.Lectures.AsNoTracking().SingleAsync(l => l.Id == h.LectureId, ct);
            name = h.FileName; key = h.OriginalKey; courseId = l.CourseId; classId = l.ClassId;
        }
        var courseName = await db.Courses.IgnoreQueryFilters().Where(c => c.Id == courseId).Select(c => c.Name).SingleOrDefaultAsync(ct) ?? "课程记录已缺失";
        var className = classId.HasValue ? await db.Classes.IgnoreQueryFilters().Where(c => c.Id == classId).Select(c => c.Name).SingleOrDefaultAsync(ct) : null;
        return (new(row.Id, row.Kind, row.TargetId, name, row.UploaderId, await StaffName(db, row.UploaderId, ct) ?? "上传人记录已缺失", courseId, courseName,
            classId, className, row.State, row.Revision, row.CreatedAt, row.ReviewerId, await StaffName(db, row.ReviewerId, ct), row.ReviewedAt, row.Note, SharedMatch(row)), key);
    }

    static async Task<ResearchReviewItem> Decide(Guid id, ResearchDecisionInput input, bool approve, Data db, Access access, IObjects objects, LibraryEditDb library, CancellationToken ct)
    {
        await ReviewerAccess(db, access, ct);
        var note = input.Note?.Trim(); if (string.IsNullOrEmpty(note)) note = null;
        Guard.That(input.Revision >= 0 && (note?.Length ?? 0) <= 1000, "审核版本或备注无效");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Keep reviewer enablement/role stable until the decision commits.
        Guard.That(await db.Staff.Where(s => s.Id == access.User.Id && s.Enabled && (s.Role == "admin" || s.Role == "teacher"))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Role, x => x.Role), ct) == 1, "审核权限已变更，请刷新", 403);
        var administrator = await db.Staff.AnyAsync(s => s.Id == access.User.Id && s.Role == "admin", ct);
        // Directors also retain the appointment lock; administrators do not need an appointment.
        if (!administrator) Guard.That(await db.CentralResearchSettings.Where(s => s.Id == SettingId && s.DirectorStaffId == access.User.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DirectorStaffId, x => x.DirectorStaffId), ct) == 1, "主任设置已变更，请刷新", 403);
        var row = await db.ReviewSubmissions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw new ApiException(404, "审核记录不存在");
        if (row.State != "pending") {
            Guard.That((approve ? row.State is "approved" or "reused" : row.State == "rejected") && row.Revision == input.Revision + 1 && row.ReviewerId == access.User.Id && row.Note == note,
                "审核状态已变更，请刷新", 409);
            await transaction.CommitAsync(ct); return (await Item(row, db, ct)).Item;
        }
        Guard.That(row.Revision == input.Revision && row.Kind is "book" or "handout", "审核状态已变更，请刷新", 409);
        // A matching public result may have appeared while this upload waited for review.
        var match = approve ? await SharedHandoutMatches.Find(db, objects, row.SourceSha256, ct, library) : null;
        if (match != null && !await TeacherLibraryAccess.CanReadMatch(db, row.UploaderId, match.Kind, match.CourseId, match.BookId, ct)) match = null;
        var desired = approve ? match == null ? "approved" : "reused" : "rejected";
        var matchJson = Json.Write(match); var reviewedAt = Clock.Now;
        Guard.That(await db.ReviewSubmissions.Where(s => s.Id == id && s.State == "pending" && s.Revision == input.Revision)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, desired).SetProperty(x => x.Revision, input.Revision + 1)
                .SetProperty(x => x.ReviewerId, (Guid?)access.User.Id).SetProperty(x => x.ReviewedAt, (DateTimeOffset?)reviewedAt)
                .SetProperty(x => x.Note, note).SetProperty(x => x.SharedMatchJson, matchJson), ct) == 1, "审核状态已变更，请刷新", 409);
        var targetState = match != null ? ReusedState : approve ? "queued" : "rejected";
        var targetChanged = row.Kind == "book"
            ? await db.BookImports.Where(b => b.Id == row.TargetId && b.State == WaitingState).ExecuteUpdateAsync(s => s.SetProperty(b => b.State, targetState).SetProperty(b => b.Error, (string?)null), ct)
            : await db.Handouts.Where(h => h.Id == row.TargetId && h.State == WaitingState).ExecuteUpdateAsync(s => s.SetProperty(h => h.State, targetState).SetProperty(h => h.Error, (string?)null), ct);
        Guard.That(targetChanged == 1, "原稿状态已变更，请刷新", 409);
        if (approve && match == null) {
            var work = new WorkItem { Id = StableId("research-approved-work:" + row.Id), Kind = row.Kind == "book" ? "book-auto" : "import", EntityId = row.TargetId };
            if (row.Kind == "book") {
                var book = await db.BookImports.AsNoTracking().SingleAsync(b => b.Id == row.TargetId, ct);
                if (BookPageSplits.IsPageMode(book)) { work.Id = BookPageSplits.PreviewJobId(book); work.Kind = "book-page-preview"; }
            }
            db.Work.Add(work);
        }
        db.Audits.Add(new Audit { StaffId = access.User.Id, Action = approve ? match == null ? "research.approve" : "research.approve-reused" : "research.reject", TargetId = row.Id });
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        row = await db.ReviewSubmissions.AsNoTracking().SingleAsync(s => s.Id == id, ct);
        return (await Item(row, db, ct)).Item;
    }

    public static void MapCentralResearchReview(this WebApplication app)
    {
        app.MapGet("/api/central-research/me", async (Data db, Access access, CancellationToken ct) => {
            var director = await Director(db, ct); var canReview = await CanReview(db, access, ct); var canManage = access.User.Role == "admin";
            return new { directorStaffId = director, directorName = await StaffName(db, director, ct), canReview, canManage,
                pendingCount = canReview || canManage ? await db.ReviewSubmissions.CountAsync(s => s.State == "pending", ct) : 0 };
        });
        app.MapPut("/api/central-research/settings", async (ResearchDirectorInput input, Data db, Access access, CancellationToken ct) => {
            access.Admin();
            Guard.That(input.DirectorStaffId == null || await db.Staff.AnyAsync(s => s.Id == input.DirectorStaffId && s.Enabled && (s.Role == "teacher" || s.Role == "admin"), ct), "请选择启用的教师或管理员账号");
            var setting = await db.CentralResearchSettings.SingleOrDefaultAsync(s => s.Id == SettingId, ct);
            if (setting == null) { setting = new CentralResearchSetting { Id = SettingId }; db.CentralResearchSettings.Add(setting); }
            setting.DirectorStaffId = input.DirectorStaffId;
            db.Audits.Add(new Audit { StaffId = access.User.Id, Action = "research.director.set", TargetId = SettingId }); await db.SaveChangesAsync(ct);
            return new { directorStaffId = setting.DirectorStaffId, directorName = await StaffName(db, setting.DirectorStaffId, ct) };
        });
        app.MapGet("/api/central-research/submissions", async (string? state, int? page, int? pageSize, Data db, Access access, CancellationToken ct) => {
            await ListAccess(db, access, ct); var selected = state ?? "pending"; var index = Math.Clamp(page ?? 0, 0, 100000); var size = Math.Clamp(pageSize ?? 30, 1, 100);
            Guard.That(selected == "all" || States.Contains(selected), "审核状态无效");
            var query = db.ReviewSubmissions.AsNoTracking().Where(s => selected == "all" || s.State == selected); var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id).Skip(index * size).Take(size).ToArrayAsync(ct);
            var items = new List<ResearchReviewItem>(); foreach (var row in rows) items.Add((await Item(row, db, ct)).Item);
            return new { items, total, page = index, pageSize = size };
        });
        app.MapGet("/api/central-research/submissions/{id:guid}", async (Guid id, Data db, Access access, Files files, CancellationToken ct) => {
            var row = await db.ReviewSubmissions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw new ApiException(404, "审核记录不存在");
            Guard.That(row.UploaderId == access.User.Id || access.User.Role == "admin" || await CanReview(db, access, ct), "无权查看审核原稿", 403);
            var detail = await Item(row, db, ct);
            if (row.UploaderId != access.User.Id) {
                await TeacherLibraryAccess.RequireCourse(db, access, detail.Item.CourseId, ct);
                if (detail.Item.ClassId.HasValue) await access.Class(detail.Item.ClassId.Value, detail.Item.CourseId);
            }
            var extension = Path.GetExtension(detail.Item.FileName).ToLowerInvariant();
            var type = extension == ".pdf" ? "application/pdf" : extension == ".docx" ? "application/vnd.openxmlformats-officedocument.wordprocessingml.document" : "application/msword";
            return new { item = detail.Item with { SharedMatch = await VisibleMatch(row, access.User.Id, db, ct) }, sourceUrl = await files.Grant(detail.SourceKey, type, detail.Item.FileName, staffId: access.User.Id, classId: detail.Item.ClassId, courseId: detail.Item.CourseId, sourceKind: row.Kind, sourceId: row.TargetId) };
        });
        app.MapPost("/api/central-research/submissions/{id:guid}/approve", async (Guid id, ResearchDecisionInput input, Data db, Access access, IObjects objects, LibraryEditDb library, CancellationToken ct) => new { item = await Decide(id, input, true, db, access, objects, library, ct) });
        app.MapPost("/api/central-research/submissions/{id:guid}/reject", async (Guid id, ResearchDecisionInput input, Data db, Access access, IObjects objects, LibraryEditDb library, CancellationToken ct) => new { item = await Decide(id, input, false, db, access, objects, library, ct) });
    }
}
