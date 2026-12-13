using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

public sealed record CourseBookPublication(bool Published, string? PublisherName, DateTimeOffset? PublishedAt, bool CanPublish);

public static class PublishedCourseBooks
{
    const string PublishAction = "book.library.publish";
    sealed record Snapshot(BookImport Book, Course Course, BookSection[] Sections, Lecture[] Lectures, Handout[] Handouts, Question[] Questions);

    static async Task StaffAccess(Data db, Access access, CancellationToken ct)
    {
        var actor = access.User;
        Guard.That(actor.Role is "teacher" or "admin" && await db.Staff.AnyAsync(s => s.Id == actor.Id && s.Enabled && (s.Role == "teacher" || s.Role == "admin"), ct), "需要启用的教师或管理员账号", 403);
    }

    internal static bool Reviewed(Question q)
    {
        try { return q.Confirmed && WordDocuments.ReadableBlocks(q) && Json.Read<string[]>(q.PreviewsJson) is { Length: > 0 } previews && previews.All(x => !string.IsNullOrWhiteSpace(x)) && !Json.Read<Issue[]>(q.IssuesJson).Any(x => x.Blocking); }
        catch (JsonException) { return false; }
    }

    static async Task<Snapshot?> Load(Guid id, Data db, CancellationToken ct)
    {
        var b = await db.BookImports.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.ClassId == null, ct);
        if (b == null || b.State != "split" || !string.IsNullOrEmpty(b.Error)) return null;
        var course = await db.Courses.AsNoTracking().SingleOrDefaultAsync(c => c.Id == b.CourseId && !c.Retired, ct);
        if (course == null) return null;
        BookSection[] sections;
        try { sections = Json.Read<BookSection[]>(b.SectionsJson); } catch (JsonException) { return null; }
        if (sections.Length == 0 || sections.Any(s => s.Kind is not ("lesson" or "reference" or "exclude"))) return null;
        var lessons = sections.Where(s => s.Kind == "lesson").ToArray();
        if (lessons.Length == 0 || lessons.Any(s => !s.HandoutId.HasValue)) return null;
        var ids = lessons.Select(s => s.HandoutId!.Value).ToArray();
        if (ids.Distinct().Count() != ids.Length) return null;
        var hs = await db.Handouts.AsNoTracking().Where(h => ids.Contains(h.Id)).OrderBy(h => h.Id).ToArrayAsync(ct);
        if (hs.Length != ids.Length || hs.Any(h => h.State is not ("draft" or "published") || !string.IsNullOrEmpty(h.Error))) return null;
        var lids = hs.Select(h => h.LectureId).Distinct().ToArray();
        var lectures = await db.Lectures.AsNoTracking().Where(l => lids.Contains(l.Id) && l.ClassId == null && l.CourseId == b.CourseId).OrderBy(l => l.Id).ToArrayAsync(ct);
        if (lectures.Length != lids.Length || lessons.Any(s => !hs.Any(h => h.Id == s.HandoutId && lectures.Any(l => l.Id == h.LectureId && l.Sequence == s.Sequence)))) return null;
        var qs = await db.Questions.AsNoTracking().Where(q => ids.Contains(q.HandoutId)).OrderBy(q => q.Id).ToArrayAsync(ct);
        if (hs.Any(h => !qs.Any(q => q.HandoutId == h.Id)) || qs.Any(q => !Reviewed(q))) return null;
        return new(b, course, sections, lectures, hs, qs);
    }

    // The audit identity binds the publication to immutable source keys and the exact reviewed
    // revisions. No new publication column is needed; any later edit invalidates the public view.
    static Guid PublicationId(Snapshot s)
    {
        var content = Json.Write(new {
            s.Book.Id, s.Book.CourseId, s.Book.ClassId, s.Book.Revision, s.Book.SectionsJson, s.Book.FileName, s.Book.OriginalKey, s.Book.NormalizedKey,
            lectures = s.Lectures.Select(l => new { l.Id, l.CourseId, l.ClassId, l.Sequence, l.Title }),
            handouts = s.Handouts.Select(h => new { h.Id, h.LectureId, h.Revision, h.Version, h.State, h.FileName, h.OriginalKey, h.SourcePdfKey, h.NormalizedKey }),
            questions = s.Questions.Select(q => new { q.Id, q.HandoutId, q.Revision, q.Order, q.Label, q.Confirmed, q.BlocksJson, q.PreviewsJson, q.IssuesJson })
        });
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("course-book-publication-v1:" + content))[..16]);
    }

    static async Task<Audit?> Publication(Snapshot? snapshot, Data db, CancellationToken ct)
    {
        if (snapshot == null || snapshot.Handouts.Any(h => h.State != "published")) return null;
        var id = PublicationId(snapshot);
        return await db.Audits.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.Action == PublishAction && x.TargetId == snapshot.Book.Id, ct);
    }

    static async Task<string> Publisher(Audit audit, Data db, CancellationToken ct) =>
        await db.Staff.IgnoreQueryFilters().Where(s => s.Id == audit.StaffId).Select(s => s.Name).SingleOrDefaultAsync(ct) ?? "发布人记录已缺失";

    internal static async Task<Guid[]> BankHandouts(Data db,CancellationToken ct) {
        var ids=await db.Audits.Where(a=>a.Action==PublishAction).Select(a=>a.TargetId).Distinct().ToArrayAsync(ct);var handouts=new List<Guid>();
        foreach(var id in ids){var snapshot=await Load(id,db,ct);if(await Publication(snapshot,db,ct)!=null)handouts.AddRange(snapshot!.Handouts.Select(h=>h.Id));}
        return handouts.Distinct().ToArray();
    }

    public static async Task<CourseBookPublication> Status(BookImport book, Data db, Access access, CancellationToken ct)
    {
        if (book.ClassId.HasValue) return new(false, null, null, false);
        var snapshot = await Load(book.Id, db, ct); var audit = await Publication(snapshot, db, ct);
        var canManage = access.User.Role == "admin" || await access.CentralMaterial() || book.StaffId == access.User.Id || await access.OwnsCourse(book.CourseId);
        return new(audit != null, audit == null ? null : await Publisher(audit, db, ct), audit?.CreatedAt, canManage && snapshot != null && audit == null);
    }

    static async Task<(Snapshot Snapshot, Audit Audit)> Public(Guid id, Data db, Access access, CancellationToken ct)
    {
        await StaffAccess(db, access, ct); var snapshot = await Load(id, db, ct); var audit = await Publication(snapshot, db, ct);
        Guard.That(snapshot != null && audit != null, "讲义尚未发布到共享书架或内容已变更", 404);
        await TeacherLibraryAccess.RequireBook(db, access, snapshot!.Book, ct);
        return (snapshot!, audit!);
    }

    internal static async Task<SharedHandoutMatch?> FindSharedHash(Data db, IObjects objects, string sha256, CancellationToken ct)
    {
        var ids = await db.Audits.Where(a => a.Action == PublishAction).Select(a => a.TargetId).Distinct().ToArrayAsync(ct);
        foreach (var id in ids.Order()) {
            var snapshot = await Load(id, db, ct);
            if (await Publication(snapshot, db, ct) == null || !await SharedHandoutMatches.OriginalMatches(objects, snapshot!.Book, sha256, ct)) continue;
            var book = snapshot.Book;
            return new("published-book", book.CourseId, snapshot.Course.Name, null, book.Id, Path.GetFileNameWithoutExtension(book.FileName), book.FileName,
                snapshot.Lectures.Select(l => l.Id).ToArray(), new() { ["course"] = book.CourseId.ToString(), ["book"] = book.Id.ToString(), ["bookSource"] = "published-book" });
        }
        return null;
    }

    public static void MapPublishedCourseBooks(this WebApplication app)
    {
        app.MapPost("/api/books/{id:guid}/publish-library", async (Guid id, PublishInput input, Data db, Access access, IObjects objects, IConfiguration config, CancellationToken ct) => {
            await StaffAccess(db, access, ct);
            var book = await db.BookImports.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id, ct) ?? throw new ApiException(404, "讲义不存在");
            await TeacherLibraryAccess.RequireBook(db, access, book, ct);
            Guard.That(book.ClassId == null, "班级讲义不能发布到共享书架", 403);
            await CentralResearchReview.RequireApproved("book", id, db, ct);
            Guard.That(access.User.Role == "admin" || await access.CentralMaterial() || book.StaffId == access.User.Id || await access.OwnsCourse(book.CourseId), "只有上传者、课程创建者或管理员可以发布", 403);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Locks the book before loading its exact children, and serializes repeated requests.
            Guard.That(await db.BookImports.Where(b => b.Id == id && b.ClassId == null && b.State == "split" && b.Revision == input.Revision)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.Revision, b => b.Revision), ct) == 1, "讲义已变更或尚未拆分完成，请刷新", 409);
            var snapshot = await Load(id, db, ct);
            Guard.That(snapshot != null, "请确认全部讲次和题目并处理异常后再发布", 409);
            var previous = await Publication(snapshot, db, ct);
            if (previous == null) {
                foreach (var h in snapshot!.Handouts) {
                    var next = h.State == "draft" ? h.Revision + 1 : h.Revision;
                    Guard.That(await db.Handouts.Where(x => x.Id == h.Id && x.Revision == h.Revision && x.State == h.State)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "published").SetProperty(x => x.Revision, next), ct) == 1, "讲义校对内容已变更，请刷新", 409);
                    if (h.State == "draft") db.Audits.Add(new Audit { StaffId = access.User.Id, Action = "handout.publish", TargetId = h.Id });
                }
                var published = await Load(id, db, ct);
                Guard.That(published != null && published.Handouts.All(h => h.State == "published"), "讲义校对内容已变更，请刷新", 409);
                previous = new Audit { Id = PublicationId(published!), StaffId = access.User.Id, Action = PublishAction, TargetId = id };
                db.Audits.Add(previous); await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            // Completed refreshes the whole parent-book snapshot; once is enough for all children.
            await HandoutReuse.Completed(db, objects, snapshot!.Handouts[0].Id, config, ct);
            return new CourseBookPublication(true, await Publisher(previous, db, ct), previous.CreatedAt, false);
        });

        app.MapGet("/api/published-course-books", async (Data db, Access access, CancellationToken ct) => {
            access.Admin();
            var ids = await db.Audits.Where(a => a.Action == PublishAction).Select(a => a.TargetId).Distinct().ToArrayAsync(ct);
            var rows = new List<(Snapshot Snapshot, Audit Audit, string Publisher)>();
            foreach (var id in ids) { var snapshot = await Load(id, db, ct); var audit = await Publication(snapshot, db, ct); if (audit != null) rows.Add((snapshot!, audit, await Publisher(audit, db, ct))); }
            return new { courses = rows.GroupBy(x => x.Snapshot.Course.Id).Select(g => new {
                courseId = g.Key, courseName = g.First().Snapshot.Course.Name,
                materials = g.OrderByDescending(x => x.Audit.CreatedAt).Select(x => new {
                    id = x.Snapshot.Book.Id, courseId = g.Key, lectureIds = x.Snapshot.Lectures.Select(l => l.Id), role = "handout", audience = "both",
                    title = Path.GetFileNameWithoutExtension(x.Snapshot.Book.FileName), fileName = x.Snapshot.Book.FileName,
                    materialVersion = x.Snapshot.Handouts.Max(h => h.Version), bytes = 0,
                    originalRelativePath = "老师发布/" + x.Snapshot.Course.Name + "/" + x.Snapshot.Book.FileName,
                    format = Path.GetExtension(x.Snapshot.Book.FileName).TrimStart('.').ToLowerInvariant(), sourceKind = "published-book",
                    publisherName = x.Publisher, publishedAt = x.Audit.CreatedAt
                })
            }) };
        });

        app.MapGet("/api/published-course-books/{id:guid}", async (Guid id, Data db, Access access, IObjects objects, Files files, CancellationToken ct) => {
            var (s, audit) = await Public(id, db, access, ct); var b = s.Book;
            var pdf = Path.GetExtension(b.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? b.OriginalKey : await BookImports.SourcePdfKey(id, objects, ct);
            return new {
                book = new { b.Id, b.CourseId, courseName = s.Course.Name, title = Path.GetFileNameWithoutExtension(b.FileName), b.FileName, publisherName = await Publisher(audit, db, ct), publishedAt = audit.CreatedAt },
                lectures = s.Sections.Where(x => x.Kind == "lesson").Select(x => { var h = s.Handouts.Single(h => h.Id == x.HandoutId); var l = s.Lectures.Single(l => l.Id == h.LectureId); return new { l.Id, handoutId = h.Id, l.Sequence, l.Title, questionCount = s.Questions.Count(q => q.HandoutId == h.Id) }; }),
                sourceUrl = await files.Grant(b.OriginalKey, Path.GetExtension(b.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "application/octet-stream", b.FileName, staffId: access.User.Id, courseId: b.CourseId, sourceKind: "book", sourceId: b.Id),
                sourcePdfUrl = pdf.Length > 0 ? await files.Grant(pdf, "application/pdf", "原讲义.pdf", staffId: access.User.Id, courseId: b.CourseId, sourceKind: "book", sourceId: b.Id) : null
            };
        });

        app.MapGet("/api/published-course-books/{id:guid}/lectures/{handoutId:guid}/print-source", async (Guid id, Guid handoutId, Data db, Access access, Files files, IObjects objects, CancellationToken ct) => {
            var (snapshot, _) = await Public(id, db, access, ct);
            var handout = snapshot.Handouts.SingleOrDefault(h => h.Id == handoutId) ?? throw new ApiException(404, "此讲义不属于当前书籍");
            return await PrintOriginals.HandoutSource(handout, snapshot.Lectures.Single(l => l.Id == handout.LectureId), access, files, objects, ct, shared: true);
        });

        app.MapGet("/api/published-course-books/{id:guid}/lectures/{handoutId:guid}", async (Guid id, Guid handoutId, Data db, Access access, Files files, CancellationToken ct) => {
            var (s, _) = await Public(id, db, access, ct);
            var h = s.Handouts.SingleOrDefault(h => h.Id == handoutId) ?? throw new ApiException(404, "此讲义不属于当前书籍");
            var l = s.Lectures.Single(l => l.Id == h.LectureId); var questions = new List<object>();
            foreach (var q in s.Questions.Where(q => q.HandoutId == h.Id).OrderBy(q => q.Order)) {
                var previews = new List<string>();
                foreach (var key in Json.Read<string[]>(q.PreviewsJson)) previews.Add(await files.Grant(key, "image/png", "题目预览.png", staffId: access.User.Id, courseId: s.Book.CourseId, sourceKind: "book", sourceId: s.Book.Id));
                questions.Add(new { q.Id, q.Label, text = string.Join("\n", Json.Read<ContentBlock[]>(q.BlocksJson).Select(b => b.Text)), previews });
            }
            return new { title = l.Title, sequence = l.Sequence, questions };
        });
    }
}
