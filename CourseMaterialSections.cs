using System.Text.Json;
using Microsoft.EntityFrameworkCore;
namespace Siyue;

public sealed record CourseMaterialSourceLecture(Guid Id, int Sequence, string Title, int? StartPage, int? EndPage, Guid[] QuestionIds);
public sealed record CourseMaterialSourceSections(Guid MaterialId, Guid CourseId, string SourceSha256,
    Guid? SourceEditionId, CourseMaterialSourceLecture[] Lectures);
public sealed record CourseMaterialLectureSection(Guid Id, int Sequence, string Title, int? StartPage, int? EndPage,
    Guid[] QuestionIds, bool PreviewAvailable);
public sealed record CourseMaterialSectionsResult(Guid MaterialId, Guid? SourceEditionId, CourseMaterialLectureSection[] Lectures);

public static class CourseMaterialSectionIndex
{
    // Private assembly metadata: the browser receives only the currently authorized material's sections.
    static readonly Lazy<IReadOnlyDictionary<Guid, CourseMaterialSourceSections>> Sources = new(() => {
        using var input = typeof(CourseMaterialSectionIndex).Assembly.GetManifestResourceStream("Siyue.CourseMaterialSections.json")
            ?? throw new InvalidOperationException("Missing material section index");
        var rows = JsonSerializer.Deserialize<CourseMaterialSourceSections[]>(input, Json.Options)
            ?? throw new InvalidOperationException("Invalid material section index");
        return rows.ToDictionary(x => x.MaterialId);
    });

    public static CourseMaterialSectionsResult Read(CourseMaterial material, Lecture[] lectures) =>
        Resolve(material, lectures, Sources.Value.GetValueOrDefault(material.Id));

    public static CourseMaterialSectionsResult Resolve(CourseMaterial material, Lecture[] lectures, CourseMaterialSourceSections? source)
    {
        var matched = source is not null && source.MaterialId == material.Id && source.CourseId == material.CourseId
            && string.Equals(source.SourceSha256, material.SourceSha256, StringComparison.Ordinal);
        var evidence = matched ? source!.Lectures : [];
        var isPdf = Path.GetExtension(material.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        var result = lectures.Where(l => material.LectureIds.Contains(l.Id) && l.CourseId == material.CourseId && l.ClassId == null)
            .OrderBy(l => l.Sequence).ThenBy(l => l.Id).Select(l => {
                var candidates = evidence.Where(x => x.Id == l.Id).ToArray();
                var section = candidates.Length == 1 ? candidates[0] : null;
                // These ranges refer only to the immutable original PDF, never a reflowed edition.
                var hasRange = isPdf && section?.StartPage is >= 1 && section.EndPage >= section.StartPage && section.EndPage <= 500;
                var questions = section?.QuestionIds.Where(id => id != Guid.Empty).Distinct().ToArray() ?? [];
                return new CourseMaterialLectureSection(l.Id, l.Sequence, l.Title,
                    hasRange ? section!.StartPage : null, hasRange ? section!.EndPage : null, questions, hasRange || questions.Length > 0);
            }).ToArray();
        return new(material.Id, matched ? source!.SourceEditionId : null, result);
    }
}

public static partial class CourseMaterials
{
    static void MapCourseMaterialSections(this WebApplication app)
    {
        app.MapGet("/api/course-material-library/{id:guid}/{materialId:guid}/sections",
            async (Guid id, Guid materialId, Data db, Access a, IObjects objects, CancellationToken ct) => {
                await TeacherLibraryAccess.RequireCourse(db, a, id, ct);
                var index = await ReadLibrary(objects, ct);
                Guard.That(index.Courses.Any(c => c.CourseId == id && c.SharedToTeachers), "资料未共享到教师讲义库", 403);
                Valid(await db.Courses.AnyAsync(c => c.Id == id, ct), "共享索引包含不存在的课程");
                var manifest = await Read(objects, id, ct, required: true);
                await ValidateLectures(db, id, manifest, ct);
                var material = manifest.Materials.SingleOrDefault(m => m.Id == materialId)
                    ?? throw new ApiException(404, "课程资料不存在");
                var lectures = await db.Lectures.AsNoTracking()
                    .Where(l => material.LectureIds.Contains(l.Id) && l.CourseId == id && l.ClassId == null).ToArrayAsync(ct);
                return CourseMaterialSectionIndex.Read(material, lectures);
            });
    }
}
