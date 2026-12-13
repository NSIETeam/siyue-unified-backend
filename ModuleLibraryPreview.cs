namespace Siyue;

public sealed partial class ModuleLibrary
{
    // Grant the derivative with the same teaching relationship as its original.
    async Task<object> GrantSource(Source source, string key, string type, string fileName)
    {
        var kind = source.Card.Kind switch { "book" => "book", "handout" => "handout", "file" => "upload", _ => null };
        var url = await files.Grant(key, type, fileName, access.User.Id,
            courseId: source.Course, sourceKind: kind, sourceId: source.Id);
        return new { fileName, url };
    }

    public async Task<object> SourcePreview(string id, CancellationToken ct)
    {
        var source = await Allowed(id, ct);
        var extension = Path.GetExtension(source.File).ToLowerInvariant();
        if (extension is ".pdf" or ".png" or ".jpg" or ".jpeg")
            return await Original(id, ct);
        var name = Path.GetFileNameWithoutExtension(source.File) + ".pdf";
        if (source.Handout is { SourcePdfKey.Length: > 0 } handout)
            return await GrantSource(source, handout.SourcePdfKey, "application/pdf", name);
        Guard.That(extension is ".docx" or ".doc", "该格式可下载原件查看", 422);

        var stamp = LibraryObjects.Sha(Json.Write(new { source.Card.Id, source.Version, source.Key, extension }));
        var directory = Path.Combine(labels.Root, "module-previews", stamp);
        var key = "module-library/previews/" + stamp + ".pdf";
        var marker = Path.Combine(directory, "ready.json");
        if (!File.Exists(marker)) {
            await using var held = await ResearchStore.Lock(directory, "preview.lock", ct);
            if (!File.Exists(marker)) {
                var work = Directory.CreateTempSubdirectory("siyue-source-preview-").FullName;
                try {
                    var input = source.Draft is {} draft
                        ? Path.Combine(research.Dir(draft.Owner, draft.Id), "original" + extension)
                        : await words.Materialize(source.Key, work, "original" + extension, ct);
                    Guard.That(File.Exists(input), "讲义原件未找到", 404);
                    if (extension == ".docx") WordDocuments.CheckPackage(input);
                    var pdf = await words.Convert(input, "pdf", work, ct);
                    await using var bytes = File.OpenRead(pdf);
                    await objects.Put(key, bytes, "application/pdf", ct);
                    await ResearchStore.Write(marker, true, ct);
                } finally { Directory.Delete(work, true); }
            }
        }
        return await GrantSource(source, key, "application/pdf", name);
    }
}
