using Microsoft.EntityFrameworkCore;
namespace Siyue;

public static class TeacherOriginals
{
    public sealed class Original
    {
        public Guid Id { get; init; }
        public Guid CourseId { get; init; }
        public string FileName { get; init; } = "";
        public string Key { get; init; } = "";
        public int Version { get; init; }
        public object Material() => new { Id, CourseId, FileName, title = Path.GetFileNameWithoutExtension(FileName),
            role = "handout", audience = "teacher", materialVersion = Version, bytes = 0, lectureIds = Array.Empty<Guid>(),
            originalRelativePath = FileName, format = Path.GetExtension(FileName).TrimStart('.').ToLowerInvariant(), sourceKind = "upload" };
    }

    static IQueryable<ExportDocument> ClassHandouts(Data db, Actor user)
    {
        var bound = TeacherLibraryAccess.BoundCourses(db, user.Id);
        return db.Documents.Where(d => d.Kind == "file" && d.MaterialKind == "handout" && d.CourseId.HasValue &&
            (user.Role == "admin" || user.Role == "teacher" && (d.StaffId == user.Id || bound.Contains(d.CourseId.Value))));
    }

    public static IQueryable<Original> Query(Data db, Actor user)
    {
        var books = TeacherLibraryAccess.Books(db, user).Select(b => new { b.Id, b.CourseId, b.FileName, Key = b.OriginalKey, Version = 1 });
        var split = TeacherLibraryAccess.SplitHandouts(db);
        var handouts = from h in TeacherLibraryAccess.Handouts(db, user) join l in db.Lectures.IgnoreQueryFilters() on h.LectureId equals l.Id
                      where !split.Contains(h.Id) select new { h.Id, l.CourseId, h.FileName, Key = h.OriginalKey, h.Version };
        var files = ClassHandouts(db, user).Select(d => new { d.Id, CourseId = d.CourseId!.Value, FileName = d.SourceFileName, Key = d.SourceKey, Version = 1 });
        return books.Concat(handouts).Concat(files).Where(x => x.Key != "").Select(x => new Original { Id = x.Id, CourseId = x.CourseId, FileName = x.FileName, Key = x.Key, Version = x.Version });
    }

    public static string ContentType(string extension) => extension switch {
        ".pdf" => "application/pdf", ".docx" => WordDocuments.DocxType, ".doc" => "application/msword",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", _ => "application/octet-stream"
    };
}
