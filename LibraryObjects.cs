using System.Security.Cryptography;
using System.Text;
using System.IO.Compression;
using System.Xml.Linq;
namespace Siyue;

public sealed class LibraryObjects(IObjects objects) {
    public static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Sha(string text) => Sha(Encoding.UTF8.GetBytes(text));
    public async Task<byte[]> Read(string key, string? expectedHash, CancellationToken ct, int max = 128 * 1024 * 1024) {
        Guard.That(key.StartsWith("library-content/", StringComparison.Ordinal) || key.StartsWith("course-materials/", StringComparison.Ordinal), "教材文件路径不在允许范围", 409);
        await using var source = await objects.Get(key, ct); using var buffer = new MemoryStream(); var bytes = new byte[65536];
        for (;;) { var n = await source.ReadAsync(bytes,ct); if (n == 0) break; Guard.That(buffer.Length + n <= max, "教材文件超过大小限制", 422); buffer.Write(bytes,0,n); }
        var value = buffer.ToArray(); Guard.That(value.Length > 0 && (expectedHash == null || Sha(value) == expectedHash), "教材文件指纹不符，请重新核对", 409); return value;
    }
    public async Task<(string Key,string Hash)> Put(byte[] value, string extension, string type, CancellationToken ct) {
        Guard.That(extension is ".json" or ".docx" or ".pdf" or ".png" or ".jpg" or ".bin", "文件类型不支持");
        var hash = Sha(value); var key = $"library-content/sha256/{hash}{extension}";
        try { var old = await Read(key,hash,ct); Guard.That(old.AsSpan().SequenceEqual(value), "内容地址发生冲突", 409); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException || e is Amazon.S3.AmazonS3Exception { StatusCode: System.Net.HttpStatusCode.NotFound }) {
            await objects.Put(key,new MemoryStream(value,false),type,ct);
        }
        return (key,hash);
    }
    public async Task<CanonicalPayload> Payload(LibraryCanonicalQuestion q, CancellationToken ct) {
        var bytes = await Read(q.PayloadKey,q.PayloadSha256,ct,8*1024*1024);
        var payload = System.Text.Json.JsonSerializer.Deserialize<CanonicalPayload>(bytes,Json.Options) ?? throw new ApiException(409,"规范题内容损坏");
        Guard.That(payload.SchemaVersion == 1 && payload.Blocks.Length is > 0 and <= 1000, "规范题结构不支持", 409); return payload;
    }
    public static string[] Blocks(string docx) {
        using var zip = ZipFile.OpenRead(docx); using var s = (zip.GetEntry("word/document.xml") ?? throw new ApiException(422,"Word缺少正文")).Open();
        var body = XDocument.Load(s).Root?.Element(WordDocuments.W+"body") ?? throw new ApiException(422,"Word缺少正文");
        return BookStructure.Blocks(body).Select(x => x.ToString(SaveOptions.DisableFormatting)).ToArray();
    }
}

public sealed record LibraryRenderedFiles(string DocxKey,string DocxSha256,string PdfKey,string PdfSha256,string[] Blocks);
public interface ILibraryEditionRenderer {
    Task<LibraryRenderedFiles> Replace(LibraryEdition source, LibraryOccurrence occurrence, CanonicalPayload replacement,CancellationToken ct);
}
public sealed class LibraryRenderGate {
    readonly SemaphoreSlim gate=new(1,1);
    public async Task<T> Run<T>(Func<Task<T>> render,CancellationToken ct) {
        Guard.That(await gate.WaitAsync(0,ct),"已有教材正在生成新版，请稍后再试",429);
        try{return await render();}finally{gate.Release();}
    }
}
public sealed class LibraryEditionRenderer(LibraryObjects blobs, WordDocuments word,LibraryRenderGate gate) : ILibraryEditionRenderer {
    public Task<LibraryRenderedFiles> Replace(LibraryEdition source,LibraryOccurrence occurrence,CanonicalPayload replacement,CancellationToken ct)=>gate.Run(()=>Render(source,occurrence,replacement,ct),ct);
    async Task<LibraryRenderedFiles> Render(LibraryEdition source,LibraryOccurrence occurrence,CanonicalPayload replacement,CancellationToken ct) {
        var dir = Path.Combine(Path.GetTempPath(),"siyue-library-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try {
            var original=Path.Combine(dir,"source.docx"); await File.WriteAllBytesAsync(original,await blobs.Read(source.DocxKey,source.DocxSha256,ct),ct);
            var context=Path.Combine(dir,"context.docx"); await File.WriteAllBytesAsync(context,await blobs.Read(replacement.ContextDocxKey,replacement.ContextDocxSha256,ct),ct);
            var assets=new Dictionary<string,LibraryDocumentRenderer.AssetInput>();
            foreach(var (rid,asset) in replacement.Assets) assets.Add(rid,new(await blobs.Read(asset.ObjectKey,asset.Sha256,ct,16*1024*1024),asset.ContentType,asset.Sha256));
            var output=Path.Combine(dir,"教材新版.docx");
            LibraryDocumentRenderer.Render(original,output,occurrence.RangeStart,occurrence.RangeEnd,occurrence.BlocksSha256,replacement.Blocks,assets,occurrence.Label,context);
            WordDocuments.CheckPackage(output);
            // Conversion is local and uses the exact production Word converter. It makes no model/OCR request.
            var pdf=await word.Convert(output,"pdf",dir,ct);
            var docxStored=await blobs.Put(await File.ReadAllBytesAsync(output,ct),".docx",WordDocuments.DocxType,ct);
            var pdfStored=await blobs.Put(await File.ReadAllBytesAsync(pdf,ct),".pdf","application/pdf",ct);
            return new(docxStored.Key,docxStored.Hash,pdfStored.Key,pdfStored.Hash,LibraryObjects.Blocks(output));
        } catch(InvalidDataException) {throw new ApiException(422,"此题的样式或正文边界尚未支持安全替换，当前版本未改变");}
        finally { Directory.Delete(dir,true); }
    }
}
