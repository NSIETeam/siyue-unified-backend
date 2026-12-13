using Microsoft.EntityFrameworkCore;
namespace Siyue;
public sealed record LibrarySeedQuestion(int Order,string Label,string Family,int RangeStart,int RangeEnd,Issue[] Issues,
    CanonicalPayload Payload,string Text,string Subject,string Stage,string Grade,string[] Tags,bool Reviewed,string SourceJson,bool BoundaryVerified=false);
// Trusted offline/maintenance entry only. Deliberately no HTTP route accepts arbitrary XML, ranges or canonical content.
public sealed class LibraryEditionImport(LibraryEditDb db,LibraryObjects blobs,LibraryCanonicalImport canonicalImport,WordDocuments word,LibraryRenderGate gate) {
    public async Task<LibraryEdition> Seed(CourseMaterial material,string fullDocx,IReadOnlyList<LibrarySeedQuestion> questions,Actor actor,Guid requestId,CancellationToken ct) {
        Guard.That(actor.Role=="admin"&&actor.Id!=Guid.Empty,"共享教材导入需要真实管理员身份",403);
        Guard.That(requestId!=Guid.Empty&&!await db.Heads.AnyAsync(x=>x.MaterialId==material.Id,ct),"教材已有版本，不能重置原稿",409);
        await blobs.Read(material.ObjectKey,material.SourceSha256,ct);
        WordDocuments.CheckPackage(fullDocx);var blocks=LibraryObjects.Blocks(fullDocx);var docx=await blobs.Put(await File.ReadAllBytesAsync(fullDocx,ct),".docx",WordDocuments.DocxType,ct);
        var previewDir=Path.Combine(Path.GetTempPath(),"siyue-library-seed-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(previewDir);byte[] pdfBytes;
        try {pdfBytes=await gate.Run(async()=>{var matchingPdf=await word.Convert(fullDocx,"pdf",previewDir,ct);return await File.ReadAllBytesAsync(matchingPdf,ct);},ct);}finally{Directory.Delete(previewDir,true);}
        Guard.That(pdfBytes.Length>5&&System.Text.Encoding.ASCII.GetString(pdfBytes,0,5)=="%PDF-","预览必须为有效PDF",422);
        var pdf=await blobs.Put(pdfBytes,".pdf","application/pdf",ct);var occurrences=new List<LibraryOccurrence>();var canonicals=new Dictionary<string,LibraryCanonicalQuestion>();var lastEnd=0;
        foreach(var q in questions.OrderBy(x=>x.RangeStart)) {
            Guard.That(q.RangeStart>=lastEnd&&q.RangeEnd>q.RangeStart&&q.RangeEnd<=blocks.Length,"题目范围重叠或越界",422); lastEnd=q.RangeEnd;
            var quality=LibraryQuestionQuality.Assess(q.Family,q.Label,q.Issues,q.BoundaryVerified);
            // Ambiguous/retained content remains in the full document, not in the deduplicated question pool.
            if(!quality.IsQuestion||!quality.Replaceable)continue;
            Guard.That(LibraryDocumentRenderer.BlocksSha256(q.Payload.Blocks)==LibraryDocumentRenderer.BlocksSha256(blocks[q.RangeStart..q.RangeEnd]),"题目内容与原正文范围不符",422);
            Guard.That(q.Payload.ContextDocxKey==docx.Key&&q.Payload.ContextDocxSha256==docx.Hash,"题目必须使用已验证的整册上下文",422);
            var canonical=await canonicalImport.Create(q.Payload,fullDocx,q.Label,q.Text,q.Subject,q.Stage,q.Grade,q.Tags,q.Reviewed,q.SourceJson,ct,actor);
            canonicals.TryAdd(canonical.Id,canonical);
            occurrences.Add(new(Guid.NewGuid(),q.Order,q.Label,canonical.Id,q.RangeStart,q.RangeEnd,LibraryDocumentRenderer.BlocksSha256(blocks[q.RangeStart..q.RangeEnd]),q.SourceJson,true,q.Issues.Where(x=>x.Code=="pdf-source-review").Select(x=>x.Message).ToArray(),q.Subject,q.Stage,q.Grade,q.Tags));
        }
        Guard.That(occurrences.Count>0,"尚无边界清楚的题目可建立题级版本",409);
        Guard.That(occurrences.Select(x=>x.Order).Distinct().Count()==occurrences.Count,"题目顺序重复",422);
        var edition=new LibraryEdition{MaterialId=material.Id,Number=1,ActorStaffId=actor.Id,ActorName=actor.Name,RequestId=requestId,RequestHash=LibraryObjects.Sha(Json.Write(new{material.Id,docx.Hash,pdfHash=pdf.Hash})),Title=material.Title,OriginalKey=material.ObjectKey,OriginalSha256=material.SourceSha256,DocxKey=docx.Key,DocxSha256=docx.Hash,PdfKey=pdf.Key,PdfSha256=pdf.Hash,OccurrencesJson=Json.Write(occurrences)};
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        db.Heads.Add(new(){MaterialId=material.Id,CourseId=material.CourseId,Revision=1});await db.SaveChangesAsync(ct);
        foreach(var q in canonicals.Values)if(!await db.Canonicals.AnyAsync(x=>x.Id==q.Id,ct))db.Canonicals.Add(q);
        db.Editions.Add(edition);db.Audits.Add(new(){StaffId=actor.Id,Action="library.material.initialize",TargetId=edition.Id});await db.SaveChangesAsync(ct);
        await db.Heads.Where(x=>x.MaterialId==material.Id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.CurrentEditionId,edition.Id),ct);await tx.CommitAsync(ct);return edition;
    }
}
