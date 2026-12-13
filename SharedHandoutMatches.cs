using Microsoft.EntityFrameworkCore;
using System.Text.Json;
namespace Siyue;

// Contains only public-library navigation, never storage keys or private class identifiers.
public sealed record SharedHandoutMatch(string Kind, Guid CourseId, string CourseName, Guid? MaterialId,
    Guid BookId, string Title, string FileName, Guid[] LectureIds, Dictionary<string, string> RouteParameters);

public static class SharedHandoutMatches
{
    static bool HashValid(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static bool Missing(Exception e) => e is FileNotFoundException or DirectoryNotFoundException || e is ApiException { Status: 404 }
        || e is Amazon.S3.AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound };
    internal static async Task<bool> Exists(IObjects objects, string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        try { await using var stream = await objects.Get(key, ct); return await stream.ReadAsync(new byte[1], ct) == 1; }
        catch (Exception e) when (!ct.IsCancellationRequested && Missing(e)) { return false; }
    }

    // The fingerprint is written only after hashing the uploaded bytes. Filename equality is
    // never a match; key/format agreement prevents a stale fingerprint from matching a new source.
    internal static async Task<bool> OriginalMatches(IObjects objects, BookImport book, string hash, CancellationToken ct)
    {
        var key = $"system/handout-reuse/v1/fingerprints/book/{book.Id}.json";
        try {
            await using var stream = await objects.Get(key, ct);
            var bytes = new byte[32769]; var count = 0;
            while (count < bytes.Length) { var n = await stream.ReadAsync(bytes.AsMemory(count), ct); if (n == 0) break; count += n; }
            if (count is > 0 and <= 32768) {
                var fp = JsonSerializer.Deserialize<SourceFingerprint>(bytes.AsSpan(0, count), Json.Options);
                if (fp != null && fp.OriginalKey == book.OriginalKey && fp.Format == Path.GetExtension(book.FileName).ToLowerInvariant() && HashValid(fp.Hash))
                    return fp.Hash == hash && await Exists(objects, book.OriginalKey, ct);
            }
        } catch (Exception e) when (!ct.IsCancellationRequested && (Missing(e) || e is JsonException)) { }
        // Historical explicit publications may predate the optional fingerprint cache.
        try { await using var source = await objects.Get(book.OriginalKey, ct); return await HandoutReuse.Hash(source, ct) == hash; }
        catch (Exception e) when (!ct.IsCancellationRequested && Missing(e)) { return false; }
    }
    sealed record SourceFingerprint(string Hash, string OriginalKey, string Format);

    public static async Task<SharedHandoutMatch?> Find(Data db, IObjects objects, string sha256, CancellationToken ct, LibraryEditDb? library = null)
    {
        Guard.That(HashValid(sha256), "原稿指纹无效");
        var index = await CourseMaterials.ReadLibrary(objects, ct);
        foreach (var entry in index.Courses.Where(c => c.SharedToTeachers).OrderBy(c => c.CourseId)) {
            var course = await db.Courses.AsNoTracking().SingleOrDefaultAsync(c => c.Id == entry.CourseId && !c.Retired, ct);
            if (course == null) continue;
            var manifest = await CourseMaterials.Read(objects, entry.CourseId, ct, required: true);
            foreach (var exact in manifest.Materials.Where(m => m.SourceSha256 == sha256).OrderByDescending(m => m.MaterialVersion).ThenBy(m => m.Id)) {
                var primary = Primary(manifest.Materials, exact);
                var ids = primary.LectureIds;
                if (ids.Length == 0) continue;
                var lectures = await db.Lectures.AsNoTracking().Where(l => ids.Contains(l.Id) && l.CourseId == course.Id && l.ClassId == null).ToArrayAsync(ct);
                if (lectures.Length != ids.Length) continue;
                var sections = CourseMaterialSectionIndex.Read(primary, lectures);
                if (!await HasParsedResult(primary, sections, objects, library, ct) || !await Exists(objects, exact.ObjectKey, ct)) continue;
                return new("material", course.Id, course.Name, exact.Id, primary.Id, primary.Title, exact.FileName,
                    sections.Lectures.Select(l => l.Id).ToArray(), new() { ["course"] = course.Id.ToString(), ["book"] = primary.Id.ToString() });
            }
        }
        // Only the explicitly published snapshot qualifies. A matching private reuse cache does not.
        return await PublishedCourseBooks.FindSharedHash(db, objects, sha256, ct);
    }

    static async Task<bool> HasParsedResult(CourseMaterial material, CourseMaterialSectionsResult sections, IObjects objects, LibraryEditDb? library, CancellationToken ct)
    {
        if (sections.Lectures.Length == 0 || sections.Lectures.Any(l => !l.PreviewAvailable) || !await Exists(objects, material.ObjectKey, ct)) return false;
        LibraryEdition? edition = null;
        if (library != null) {
            var head = await library.Heads.AsNoTracking().SingleOrDefaultAsync(h => h.MaterialId == material.Id && h.CourseId == material.CourseId, ct);
            if (head?.CurrentEditionId is Guid current)
                edition = await library.Editions.AsNoTracking().SingleOrDefaultAsync(e => e.Id == current && e.MaterialId == material.Id, ct);
            if (head?.CurrentEditionId != null && edition == null) return false;
        }
        // Matches the reader: current revised editions use stable question occurrences;
        // unchanged original PDFs can display their verified per-lecture page ranges directly.
        if ((edition == null || edition.Id == sections.SourceEditionId) && Path.GetExtension(material.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            && sections.Lectures.All(l => l.StartPage.HasValue && l.EndPage >= l.StartPage)) return true;
        if (edition == null || library == null || sections.Lectures.Any(l => l.QuestionIds.Length == 0)) return false;
        LibraryOccurrence[] occurrences;
        try { occurrences = LibraryEditing.Occurrences(edition); } catch (JsonException) { return false; }
        var wanted = sections.Lectures.SelectMany(l => l.QuestionIds).Distinct().ToArray();
        var selected = occurrences.Where(o => wanted.Contains(o.Id)).ToArray();
        if (selected.Select(o => o.Id).Distinct().Count() != wanted.Length) return false;
        var canonicalIds = selected.Select(o => o.CanonicalId).Distinct().ToArray();
        var canonical = await library.Canonicals.AsNoTracking().Where(q => canonicalIds.Contains(q.Id)).ToArrayAsync(ct);
        if (canonical.Length != canonicalIds.Length) return false;
        foreach (var q in canonical) if (string.IsNullOrWhiteSpace(q.Text) && !await Exists(objects, q.PayloadKey, ct)) return false;
        return true;
    }

    // Mirror the bookshelf's explicit provenance families. Never group by filenames/titles.
    static CourseMaterial Primary(CourseMaterial[] materials, CourseMaterial match)
    {
        var ids = new HashSet<Guid> { match.Id }; bool changed;
        do { changed = false; foreach (var m in materials) {
            if (ids.Contains(m.Id)) {
                if (m.CompanionOfMaterialId is Guid companion && materials.Any(x => x.Id == companion)) changed |= ids.Add(companion);
                if (m.PreviousMaterialId is Guid previous && materials.Any(x => x.Id == previous)) changed |= ids.Add(previous);
            } else if (m.CompanionOfMaterialId is Guid companion && ids.Contains(companion) || m.PreviousMaterialId is Guid previous && ids.Contains(previous)) changed |= ids.Add(m.Id);
        } } while (changed);
        var family = materials.Where(m => ids.Contains(m.Id)).ToArray();
        var primary = family.Where(m => !m.CompanionOfMaterialId.HasValue || !ids.Contains(m.CompanionOfMaterialId.Value)).ToArray();
        return (primary.Length > 0 ? primary : family).OrderByDescending(m => m.MaterialVersion).ThenByDescending(m => m.Role switch { "handout" => 6, "practice" => 5, "notes" => 4, "reference" => 3, "solution" => 2, "source" => 1, _ => 0 })
            .ThenByDescending(m => Path.GetExtension(m.FileName).ToLowerInvariant() switch { ".pdf" => 2, ".docx" => 1, _ => 0 }).ThenBy(m => m.Id.ToString(), StringComparer.Ordinal).First();
    }
}
