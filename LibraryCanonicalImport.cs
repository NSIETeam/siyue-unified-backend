using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
namespace Siyue;

public sealed class LibraryCanonicalImport(LibraryObjects blobs,LibraryEditDb db) {
    readonly Dictionary<string,LibraryCanonicalQuestion> prepared=new(StringComparer.Ordinal);
    public async Task<LibraryCanonicalQuestion> Create(CanonicalPayload payload,string contextDocxPath,string label,string text,string subject,string stage,string grade,string[] tags,bool reviewed,string evidenceJson,CancellationToken ct,Actor? reviewedBy=null) {
        Guard.That(!reviewed||reviewedBy is {Role:"admin"} && reviewedBy.Id!=Guid.Empty,"已审核题目必须附管理员审核身份",403);
        var assets=new Dictionary<string,byte[]>(); foreach(var (rid,a) in payload.Assets) assets.Add(rid,await blobs.Read(a.ObjectKey,a.Sha256,ct,16*1024*1024));
        Guard.That(LibraryObjects.Sha(await File.ReadAllBytesAsync(contextDocxPath,ct))==payload.ContextDocxSha256,"题目上下文指纹不符",409);
        var evidence=LibraryCanonicalizer.Compute(payload,contextDocxPath,assets,label);
        if(prepared.TryGetValue(evidence.ContentHash,out var cached))return cached;
        var existing=await db.Canonicals.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==evidence.ContentHash,ct);
        if(existing!=null){prepared.Add(existing.Id,existing);return existing;}
        var stored=await blobs.Put(Encoding.UTF8.GetBytes(Json.Write(payload)),".json","application/json",ct);
        var result=new LibraryCanonicalQuestion(){Id=evidence.ContentHash,PayloadKey=stored.Key,PayloadSha256=stored.Hash,Text=text,Subject=subject,Stage=stage,Grade=grade,TagsJson=Json.Write(tags.Distinct().ToArray()),ReviewState=reviewed?"reviewed":"pending",ReviewRevision=reviewed?1:0,ReviewedBy=reviewed?reviewedBy!.Id:null,ReviewedAt=reviewed?Clock.Now:null,ReviewEvidenceJson=reviewed?evidenceJson:"{}",EvidenceJson=Json.Write(new {identity=evidence,source=Json.Read<System.Text.Json.JsonElement>(evidenceJson)})};
        prepared.Add(result.Id,result);return result;
    }
    public async Task<LibraryCanonicalQuestion> PlainBankQuestion(string text,string subject,string stage,string grade,string[] tags,string sourceJson,CancellationToken ct,LibraryEdition? target=null) {
        var w=WordDocuments.W; var blocks=text.Split('\n').Select(line=>new XElement(w+"p",new XElement(w+"r",new XElement(w+"t",new XAttribute(XNamespace.Xml+"space","preserve"),line))).ToString(SaveOptions.DisableFormatting)).ToArray();
        // Plain bank text intentionally adopts the selected material's known formatting context.
        // It has no source style, formula object or image dependency to guess or silently discard.
        if(target!=null) {
            var context=Path.GetTempFileName();try {await File.WriteAllBytesAsync(context,await blobs.Read(target.DocxKey,target.DocxSha256,ct),ct);return await Create(new(1,blocks,[],target.DocxKey,target.DocxSha256),context,"",text,subject,stage,grade,tags,false,sourceJson,ct);}finally{File.Delete(context);}
        }
        using var bytes=new MemoryStream();
        using(var zip=new ZipArchive(bytes,ZipArchiveMode.Create,true)) {
            void Add(string path,string xml){using var stream=zip.CreateEntry(path).Open();stream.Write(Encoding.UTF8.GetBytes(xml));}
            Add("[Content_Types].xml","<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            Add("_rels/.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            Add("word/document.xml",new XElement(w+"document",new XAttribute(XNamespace.Xmlns+"w",w),new XElement(w+"body",blocks.Select(XElement.Parse),new XElement(w+"sectPr"))).ToString(SaveOptions.DisableFormatting));
            Add("word/_rels/document.xml.rels","<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>");
        }
        var content=bytes.ToArray(); var stored=await blobs.Put(content,".docx",WordDocuments.DocxType,ct); var path=Path.GetTempFileName();
        try {await File.WriteAllBytesAsync(path,content,ct);return await Create(new(1,blocks,[],stored.Key,stored.Hash),path,"",text,subject,stage,grade,tags,false,sourceJson,ct);}finally{File.Delete(path);}
    }
}
