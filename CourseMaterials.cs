using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Siyue;

public sealed record CourseMaterial(Guid Id, Guid CourseId, Guid[] LectureIds, string Role, string Audience,
    string Title, string SourceSha256, string ObjectKey, string FileName, int MaterialVersion,
    long Bytes, Guid? PreviousMaterialId = null, Guid? CompanionOfMaterialId = null, string OriginalRelativePath = "");
public sealed record CourseMaterialLibraryCourse(Guid CourseId, bool SharedToTeachers);
public sealed record CourseMaterialLibraryIndex(int SchemaVersion, long Revision, CourseMaterialLibraryCourse[] Courses);
public sealed record CourseMaterialManifest(int SchemaVersion, Guid CourseId, CourseMaterial[] Materials);

// Trusted maintenance imports append original objects and replace this manifest atomically.
// This API deliberately offers no upload, edit, delete, or publication operation.
public static partial class CourseMaterials
{
    public const string LibraryKey = "course-materials/library.json";
    public const int MaxManifestBytes = 2 * 1024 * 1024;
    public static string ManifestKey(Guid courseId) => $"course-materials/{courseId:D}/manifest.json";
    public static string SourceKey(Guid courseId, string hash, string extension) => $"course-materials/{courseId:D}/sources/{hash}{extension}";
    static readonly HashSet<string> Roles = ["handout", "practice", "solution", "notes", "source", "reference"];
    static readonly HashSet<string> Audiences = ["student", "teacher", "both"];
    static readonly Dictionary<string, string> Types = new(StringComparer.Ordinal) {
        [".pdf"] = "application/pdf", [".doc"] = "application/msword", [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".wsd"] = "application/octet-stream", [".wps"] = "application/octet-stream", [".txt"] = "text/plain; charset=utf-8"
    };
    static bool Missing(Exception e) => e is FileNotFoundException or DirectoryNotFoundException
        || e is Amazon.S3.AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound } || e is ApiException { Status: 404 };
    static void Valid([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok, string detail) => Guard.That(ok, "课程资料清单无效：" + detail + "，请联系管理员核对", 409);

    public static async Task<CourseMaterialManifest> Read(IObjects objects, Guid courseId, CancellationToken ct, bool required = false)
    {
        Stream stream;
        try { stream = await objects.Get(ManifestKey(courseId), ct); }
        catch (Exception e) when (Missing(e)) { if (required) throw new ApiException(409, "共享课程资料清单缺失，请联系管理员核对"); return new(1, courseId, []); }
        await using (stream) {
            var bytes = new byte[MaxManifestBytes + 1]; var length = 0;
            while (length < bytes.Length) { var n = await stream.ReadAsync(bytes.AsMemory(length), ct); if (n == 0) break; length += n; }
            Valid(length > 0 && length <= MaxManifestBytes, "文件为空或超过限制");
            CourseMaterialManifest? manifest;
            try { manifest = JsonSerializer.Deserialize<CourseMaterialManifest>(bytes.AsSpan(0, length), Json.Options); }
            catch (JsonException) { throw new ApiException(409, "课程资料清单损坏，请联系管理员核对"); }
            Valid(manifest != null && manifest.SchemaVersion == 1 && manifest.CourseId == courseId && manifest.Materials != null, "版本或课程不符");
            Validate(manifest!, courseId); return manifest!;
        }
    }
    public static void Validate(CourseMaterialManifest manifest, Guid courseId)
    {
        Valid(manifest.SchemaVersion == 1 && manifest.CourseId == courseId && manifest.Materials != null, "版本或课程不符");
        var items = manifest.Materials!; Valid(items.Length <= 2000, "资料数量超限");
        Valid(items.All(m => m != null) && items.Select(m => m.Id).Distinct().Count() == items.Length, "资料标识重复");
        foreach (var m in items) {
            Valid(m.Id != Guid.Empty && m.CourseId == courseId, "资料属于其他课程");
            Valid(m.LectureIds != null && m.LectureIds.All(x => x != Guid.Empty) && m.LectureIds.Distinct().Count() == m.LectureIds.Length, "讲次标识无效");
            Valid(Roles.Contains(m.Role) && Audiences.Contains(m.Audience), "资料分类无效");
            Valid(!string.IsNullOrWhiteSpace(m.Title) && m.Title.Length <= 240 && !string.IsNullOrWhiteSpace(m.FileName) && m.FileName.Length <= 240, "名称无效");
            Valid(!m.FileName.Contains('/') && !m.FileName.Contains('\\') && !m.FileName.Any(char.IsControl), "文件名包含路径");
            Valid(m.SourceSha256 != null && Regex.IsMatch(m.SourceSha256, "^[a-f0-9]{64}$"), "原稿指纹无效");
            var extension = Path.GetExtension(m.FileName).ToLowerInvariant();
            Valid(Types.ContainsKey(extension), "源格式不支持");
            Valid(m.ObjectKey == SourceKey(courseId, m.SourceSha256, extension), "原稿路径或课程不符");
            Valid(!string.IsNullOrWhiteSpace(m.OriginalRelativePath) && m.OriginalRelativePath.Length <= 1500
                && !m.OriginalRelativePath.Contains('\\') && !m.OriginalRelativePath.Any(char.IsControl)
                && m.OriginalRelativePath.Split('/').All(x => x.Length > 0 && x != "." && x != ".." && !x.Contains(':'))
                && m.OriginalRelativePath.Split('/').Last() == m.FileName, "原目录路径无效");
            Valid(m.MaterialVersion > 0 && m.Bytes > 0, "版本或文件大小无效");
        }
        var byId = items.ToDictionary(m => m.Id);
        foreach (var m in items) {
            if (m.PreviousMaterialId is Guid previous) {
                Valid(byId.TryGetValue(previous, out var old) && old.Id != m.Id && old.MaterialVersion < m.MaterialVersion && old.Role == m.Role && old.Audience == m.Audience, "前一版本关联无效");
            }
            if (m.CompanionOfMaterialId is Guid parent) {
                Valid(m.Role == "source" && byId.TryGetValue(parent, out var primary) && primary.Id != m.Id && primary.Role != "source", "源格式伴随关联无效");
            }
        }
    }
    static object PublicMaterial(CourseMaterial m) => new { m.Id, m.CourseId, m.LectureIds, m.Role, m.Audience, m.Title, m.FileName, m.MaterialVersion, m.Bytes, m.OriginalRelativePath, format = Path.GetExtension(m.FileName).TrimStart('.').ToLowerInvariant(), m.PreviousMaterialId, m.CompanionOfMaterialId };
    static async Task LibraryAccess(Data db, Access a, CancellationToken ct) {
        var user = a.User;
        Guard.That(user.Role is "teacher" or "admin" && await db.Staff.AnyAsync(s => s.Id == user.Id && s.Enabled && (s.Role == "teacher" || s.Role == "admin"), ct), "需要启用的教师或管理员账号", 403);
    }
    static async Task CheckOriginal(IObjects objects, CourseMaterial material, CancellationToken ct) {
        try { await using var original = await objects.Get(material.ObjectKey, ct); Valid(await original.ReadAsync(new byte[1], ct) == 1, "原文件为空"); }
        catch (Exception e) when (Missing(e)) { throw new ApiException(409, "课程资料原文件缺失，请联系管理员核对"); }
    }
    public static async Task<CourseMaterialLibraryIndex> ReadLibrary(IObjects objects, CancellationToken ct) {
        Stream stream;
        try { stream = await objects.Get(LibraryKey, ct); }
        catch (Exception e) when (Missing(e)) { return new(1, 0, []); }
        await using (stream) {
            var bytes = new byte[MaxManifestBytes + 1]; var length = 0;
            while (length < bytes.Length) { var n = await stream.ReadAsync(bytes.AsMemory(length), ct); if (n == 0) break; length += n; }
            Valid(length > 0 && length <= MaxManifestBytes, "共享索引为空或超过限制");
            CourseMaterialLibraryIndex? index;
            try { index = JsonSerializer.Deserialize<CourseMaterialLibraryIndex>(bytes.AsSpan(0, length), Json.Options); }
            catch (JsonException) { throw new ApiException(409, "共享讲义库索引损坏，请联系管理员核对"); }
            Valid(index != null && index.SchemaVersion == 1 && index.Revision > 0 && index.Courses != null && index.Courses.Length <= 500, "共享索引版本无效");
            Valid(index.Courses.All(x => x != null && x.CourseId != Guid.Empty) && index.Courses.Select(x => x.CourseId).Distinct().Count() == index.Courses.Length, "共享课程重复或无效");
            return index;
        }
    }
    static async Task ValidateLectures(Data db, Guid courseId, CourseMaterialManifest manifest, CancellationToken ct)
    {
        var ids = manifest.Materials.SelectMany(m => m.LectureIds).Distinct().ToArray();
        // Archived lectures remain valid source bindings; visible lecture lists exclude them.
        var valid = await db.Lectures.IgnoreQueryFilters().AsNoTracking().Where(l => l.CourseId == courseId && l.ClassId == null && ids.Contains(l.Id)).Select(l => l.Id).ToArrayAsync(ct);
        Valid(valid.Length == ids.Length, "关联讲次不属于当前课程共享讲次");
    }
    public static void MapCourseMaterials(this WebApplication app)
    {
        app.MapCourseMaterialSections();
        app.MapGet("/api/course-material-library", async (Data db, Access a, IObjects objects, CancellationToken ct) => {
            await LibraryAccess(db, a, ct);
            var index = await ReadLibrary(objects, ct);
            if (a.User.Role == "teacher") {
                var bound = await TeacherLibraryAccess.BoundCourses(db, a.User.Id).Distinct().ToArrayAsync(ct);
                var uploads = await TeacherOriginals.Query(db, a.User).OrderBy(x => x.FileName).ThenBy(x => x.Id).ToListAsync(ct);
                var ids = bound.Concat(uploads.Select(x => x.CourseId)).Distinct().ToArray();
                var names = await db.Courses.IgnoreQueryFilters().Where(c => ids.Contains(c.Id)).OrderBy(c => c.Name).ToListAsync(ct);
                var grouped = uploads.ToLookup(x => x.CourseId);
                var scoped = new List<object>();
                foreach (var course in names) {
                    var materials = new List<object>();
                    if (bound.Contains(course.Id)) {
                        var manifest = await Read(objects, course.Id, ct);
                        materials.AddRange(manifest.Materials.Select(PublicMaterial));
                    }
                    materials.AddRange(grouped[course.Id].Select(x => x.Material()));
                    if (materials.Count > 0) scoped.Add(new { courseId = course.Id, courseName = course.Name, materials });
                }
                return new { index.Revision, courses = scoped };
            }
            var courses = new List<object>();
            foreach (var entry in index.Courses.Where(c => c.SharedToTeachers)) {
                var course = await db.Courses.AsNoTracking().SingleOrDefaultAsync(c => c.Id == entry.CourseId, ct);
                Valid(course != null, "共享索引包含不存在的课程");
                var manifest = await Read(objects, entry.CourseId, ct, required: true); await ValidateLectures(db, entry.CourseId, manifest, ct);
                courses.Add(new { courseId = entry.CourseId, courseName = course.Name, materials = manifest.Materials.Select(PublicMaterial) });
            }
            return new { index.Revision, courses };
        });
        app.MapGet("/api/course-material-library/{id:guid}/{materialId:guid}/file", async (Guid id, Guid materialId, Data db, Access a, IObjects objects, Files files, CancellationToken ct) => {
            if (a.User.Role == "teacher") {
                var upload = await TeacherOriginals.Query(db, a.User).SingleOrDefaultAsync(x => x.CourseId == id && x.Id == materialId, ct);
                if (upload != null) {
                    var ext = Path.GetExtension(upload.FileName).ToLowerInvariant();
                    var url = await files.Grant(upload.Key, TeacherOriginals.ContentType(ext), upload.FileName, a.User.Id,
                        courseId: id, sourceKind: "upload", sourceId: materialId);
                    return Results.Ok(new { upload.FileName, format = ext.TrimStart('.'), url });
                }
            }
            await TeacherLibraryAccess.RequireCourse(db, a, id, ct); var index = await ReadLibrary(objects, ct);
            Guard.That(a.User.Role == "teacher" || index.Courses.Any(c => c.CourseId == id && c.SharedToTeachers), "资料未共享到教师讲义库", 403);
            Valid(await db.Courses.AnyAsync(c => c.Id == id, ct), "共享索引包含不存在的课程");
            var manifest = await Read(objects, id, ct, required: a.User.Role == "admin"); await ValidateLectures(db, id, manifest, ct);
            var m = manifest.Materials.SingleOrDefault(x => x.Id == materialId) ?? throw new ApiException(404, "课程资料不存在");
            await CheckOriginal(objects, m, ct); var extension = Path.GetExtension(m.FileName).ToLowerInvariant();
            // Full originals remain course-scoped even when their reviewed questions are shared.
            return Results.Ok(new { m.FileName, format = extension.TrimStart('.'), url = await files.Grant(m.ObjectKey, Types[extension], m.FileName, staffId: a.User.Id, courseId: id) });
        });
        app.MapGet("/api/courses/{id:guid}/materials", async (Guid id, Data db, Access a, IObjects objects, CancellationToken ct) => {
            await TeacherLibraryAccess.RequireCourse(db, a, id, ct); var manifest = await Read(objects, id, ct); await ValidateLectures(db, id, manifest, ct);
            var ids = manifest.Materials.SelectMany(m => m.LectureIds).Distinct().ToArray();
            var lectures = await db.Lectures.AsNoTracking().Where(l => ids.Contains(l.Id)).OrderBy(l => l.Sequence).Select(l => new { l.Id, l.Sequence, l.Title }).ToArrayAsync(ct);
            var course = await db.Courses.AsNoTracking().SingleAsync(c => c.Id == id, ct);
            return new { courseId = id, courseName = course.Name, lectures, materials = manifest.Materials.Select(m => new {
                m.Id, m.CourseId, m.LectureIds, m.Role, m.Audience, m.Title, m.FileName, m.MaterialVersion, m.Bytes,
                m.OriginalRelativePath, format = Path.GetExtension(m.FileName).TrimStart('.').ToLowerInvariant(), m.PreviousMaterialId, m.CompanionOfMaterialId
            }) };
        });
        app.MapGet("/api/courses/{id:guid}/materials/{materialId:guid}/file", async (Guid id, Guid materialId, Data db, Access a, IObjects objects, Files files, CancellationToken ct) => {
            await TeacherLibraryAccess.RequireCourse(db, a, id, ct); var manifest = await Read(objects, id, ct); await ValidateLectures(db, id, manifest, ct);
            var m = manifest.Materials.SingleOrDefault(x => x.Id == materialId) ?? throw new ApiException(404, "课程资料不存在");
            await CheckOriginal(objects, m, ct);
            var extension = Path.GetExtension(m.FileName).ToLowerInvariant();
            return new { m.FileName, format = extension.TrimStart('.'), url = await files.Grant(m.ObjectKey, Types[extension], m.FileName, a.User.Id, courseId: id) };
        });
    }
}
