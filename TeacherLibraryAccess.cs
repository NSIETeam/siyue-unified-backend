using Microsoft.EntityFrameworkCore;
namespace Siyue;

// Full source documents require a real teaching-course relationship. A shared question-bank
// entry and a central-research designation do not grant access to the complete original.
public static class TeacherLibraryAccess
{
    public static IQueryable<Guid> BoundCourses(Data db, Guid staffId) =>
        from a in db.Assignments join cl in db.Classes on a.ClassId equals cl.Id
        join c in db.Courses on a.CourseId equals c.Id where a.StaffId == staffId select a.CourseId;

    internal static IQueryable<Guid> SplitHandouts(Data db) =>
        db.Database.SqlQueryRaw<Guid>("SELECT links.\"HandoutId\" AS \"Value\" FROM (" + HandoutLibrary.BookHandoutLinks(db) + ") links");

    internal static IQueryable<Guid> UploadedHandouts(Data db, Guid staffId)
    {
        var children = db.Database.SqlQueryRaw<Guid>(
            "SELECT links.\"HandoutId\" AS \"Value\" FROM (" + HandoutLibrary.BookHandoutLinks(db) +
            ") links JOIN \"BookImports\" b ON links.\"BookId\"=b.\"Id\" WHERE b.\"StaffId\"={0}", staffId);
        var standalone = db.Audits.Where(a => a.StaffId == staffId && (a.Action == "handout.upload" || a.Action == "handout.reuse")).Select(a => a.TargetId);
        return standalone.Concat(db.ReviewSubmissions.Where(s => s.Kind == "handout" && s.UploaderId == staffId).Select(s => s.TargetId)).Concat(children);
    }

    public static IQueryable<Handout> Handouts(Data db, Actor user)
    {
        if (user.Role == "admin") return db.Handouts;
        var bound = BoundCourses(db, user.Id);
        var own = UploadedHandouts(db, user.Id);
        return db.Handouts.Where(h => user.Role == "teacher" && (own.Contains(h.Id) ||
            db.Lectures.Any(l => l.Id == h.LectureId && bound.Contains(l.CourseId))));
    }

    public static IQueryable<BookImport> Books(Data db, Actor user)
    {
        var bound = BoundCourses(db, user.Id);
        return user.Role == "admin" ? db.BookImports : db.BookImports.Where(b => user.Role == "teacher" &&
            (b.StaffId == user.Id || bound.Contains(b.CourseId)));
    }

    public static async Task RequireBook(Data db, Access access, BookImport book, CancellationToken ct = default) =>
        Guard.That(access.User.Role == "admin" || access.User.Role == "teacher" &&
            (book.StaffId == access.User.Id || await CanReadCourse(db, access, book.CourseId, ct)), "无权查看此讲义", 403);

    public static Task<bool> CanReadCourse(Data db, Access access, Guid courseId, CancellationToken ct = default)
        => CanReadCourse(db, access.User.Id, courseId, ct);

    public static async Task<bool> CanReadCourse(Data db, Guid staffId, Guid courseId, CancellationToken ct = default)
    {
        if (!await db.Courses.AnyAsync(c => c.Id == courseId, ct)) return false;
        var staff = await db.Staff.AsNoTracking().SingleOrDefaultAsync(s => s.Id == staffId && s.Enabled, ct);
        if (staff == null) return false;
        return staff.Role == "admin" || staff.Role == "teacher" &&
            await BoundCourses(db, staffId).ContainsAsync(courseId, ct);
    }

    public static async Task<bool> CanReadMatch(Data db, Guid staffId, string? kind, Guid courseId, Guid bookId, CancellationToken ct) =>
        await CanReadCourse(db, staffId, courseId, ct) || kind == "published-book" &&
        await db.Staff.AnyAsync(s => s.Id == staffId && s.Enabled && s.Role == "teacher", ct) &&
        await db.BookImports.AnyAsync(b => b.Id == bookId && b.StaffId == staffId && b.CourseId == courseId, ct);

    public static async Task RequireCourse(Data db, Access access, Guid courseId, CancellationToken ct = default)
    {
        Guard.That(await db.Courses.AnyAsync(c => c.Id == courseId, ct), "课程不存在", 404);
        Guard.That(await CanReadCourse(db, access, courseId, ct), "请先将课程绑定到自己的班级后查看讲义", 403);
    }
}
