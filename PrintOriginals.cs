using System.Globalization;
using System.IO.Compression;
using System.Xml;
namespace Siyue;

public static class PrintOriginals
{
    // Only read source-page references, never re-run recognition or use a whole
    // source book as a silent fallback for a single lecture.
    public static AiSourcePageReference[] ReadWindows(Stream source)
    {
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var entry = zip.GetEntry("word/document.xml") ?? throw new ApiException(422, "讲义原稿缺少正文");
        Guard.That(entry.Length <= 25_000_000, "讲义正文过大，请下载原稿后选择文件打印", 413);
        using var input = entry.Open();
        using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 25_000_000 });
        var windows = new List<AiSourcePageReference>();
        while (xml.Read()) {
            if (xml.NodeType != XmlNodeType.Element) continue;
            const string ns = "urn:siyue:ai-source";
            var raw = xml.GetAttribute("page", ns); var rawTop = xml.GetAttribute("top", ns); var rawBottom = xml.GetAttribute("bottom", ns);
            if (raw == null && rawTop == null && rawBottom == null) continue;
            int page = 0; double t = 0, b = 0;
            Guard.That(xml.LocalName == "p" && xml.NamespaceURI == "http://schemas.openxmlformats.org/wordprocessingml/2006/main" &&
                int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out page) && page is > 0 and <= 500 &&
                double.TryParse(rawTop, NumberStyles.Float, CultureInfo.InvariantCulture, out t) &&
                double.TryParse(rawBottom, NumberStyles.Float, CultureInfo.InvariantCulture, out b) &&
                double.IsFinite(t) && double.IsFinite(b) && t >= 0 && b <= 1 && t < b && windows.Count < 500,
                "本讲原稿范围无效，请重新核对拆讲", 422);
            var previous = windows.LastOrDefault();
            Guard.That(previous == null || page > previous.Page || page == previous.Page && t >= previous.Bottom, "原稿页面引用重复或顺序错误", 422);
            windows.Add(new(page, t, b));
        }
        return windows.ToArray();
    }

    public static async Task<object> HandoutSource(Handout handout, Lecture lecture, Access access, Files files, IObjects objects, CancellationToken ct, bool shared = false)
    {
        var key = handout.OriginalKey;
        var name = $"第{lecture.Sequence}讲 {lecture.Title}" + Path.GetExtension(key);
        AiSourcePageReference[] windows = [];
        if (Path.GetExtension(key).Equals(".docx", StringComparison.OrdinalIgnoreCase)) {
            await using var source = await objects.Get(key, ct);
            windows = ReadWindows(source);
            if (windows.Length > 0) {
                Guard.That(handout.SourcePdfKey.Length > 0, "本讲原稿尚未准备好，请稍后重试", 409);
                key = handout.SourcePdfKey; name = $"第{lecture.Sequence}讲 {lecture.Title}.pdf";
            }
        }
        Guard.That(key.Length > 0, "原稿尚未准备好，请稍后重试", 409);
        var type = Path.GetExtension(key).ToLowerInvariant() switch { ".pdf" => "application/pdf", ".docx" => WordDocuments.DocxType, _ => "application/octet-stream" };
        return new { url = await files.Grant(key, type, name, access.User.Id, classId: shared ? null : lecture.ClassId, courseId: lecture.CourseId, sourceKind: "handout", sourceId: handout.Id), fileName = name, windows };
    }

    public static void MapPrintOriginals(this WebApplication app)
    {
        app.MapGet("/api/print-files/source/{kind}/{id:guid}", async (string kind, Guid id, Data db, Access access, Files files, IObjects objects, CancellationToken ct) => {
            if (kind == "book") {
                var book = await db.BookImports.FindAsync([id], ct) ?? throw new ApiException(404, "讲义不存在");
                await TeacherLibraryAccess.RequireBook(db, access, book);
            if (!await access.CentralMaterial()) { if (book.ClassId.HasValue) await access.Class(book.ClassId.Value, book.CourseId); else await access.WriteCourse(book.CourseId); }
                Guard.That(book.OriginalKey.Length > 0, "原稿尚未准备好，请稍后重试", 409);
                return (object)new { url = await files.Grant(book.OriginalKey, Path.GetExtension(book.OriginalKey).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "application/octet-stream", book.FileName, access.User.Id, classId: book.ClassId, courseId: book.CourseId, sourceKind: "book", sourceId: book.Id), fileName = book.FileName, windows = Array.Empty<AiSourcePageReference>() };
            }
            Guard.That(kind == "handout", "讲义类型无效", 404);
            var handout = await access.Handout(id); var lecture = await access.Lecture(handout.LectureId);
            if (handout.State != "published") await access.WriteLecture(lecture.Id);
            return await HandoutSource(handout, lecture, access, files, objects, ct);
        });
    }
}
