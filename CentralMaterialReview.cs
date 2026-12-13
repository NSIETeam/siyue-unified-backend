using Microsoft.EntityFrameworkCore;
namespace Siyue;

public sealed record CentralMaterialReviewInput(int Revision,int ReviewRevision,bool ConfirmContent,bool ConfirmBoundary,string? Note=null);
public sealed record CentralMaterialReviewSelection(Guid OccurrenceId,int ReviewRevision);
public sealed record CentralMaterialBatchReviewInput(int Revision,CentralMaterialReviewSelection[] Questions,bool ConfirmContent,bool ConfirmBoundary,string? Note=null);
public static class CentralMaterialReview
{
    public static void MapCentralMaterialReview(this WebApplication app) {
        app.MapPost("/api/central-research/material-versions/{id:guid}/questions/{occurrenceId:guid}/review",
        async(Guid id,Guid occurrenceId,CentralMaterialReviewInput input,Data main,LibraryEditDb db,Access access,LibraryEditing edit,LibraryObjects blobs,CancellationToken ct)=> {
            await CentralResearchWorkbench.Require(main,access,ct);
            Guard.That(input.ConfirmContent&&input.Revision>0&&input.ReviewRevision>=0&&(input.Note?.Length??0)<=1000,"请逐题核对内容并提交有效版本");
            var before=await edit.Edition(id,ct);var head=await db.Heads.AsNoTracking().SingleAsync(h=>h.MaterialId==before.MaterialId,ct);
            Guard.That(head.CurrentEditionId==id&&head.Revision==input.Revision,"教材已有更新，请刷新后校对",409);
            var occurrences=LibraryEditing.Occurrences(before);var occurrence=occurrences.SingleOrDefault(o=>o.Id==occurrenceId)??throw new ApiException(404,"题目不属于当前教材版本");
            var question=await db.Canonicals.AsNoTracking().SingleOrDefaultAsync(q=>q.Id==occurrence.CanonicalId,ct)??throw new ApiException(409,"题目正文缺失");
            Guard.That(question.ReviewRevision==input.ReviewRevision,"题目已被其他人校对，请刷新",409);
            var payload=await blobs.Payload(question,ct);
            Guard.That(payload.Blocks.All(b=>!string.IsNullOrWhiteSpace(b)),"题目正文为空",409);
            var readable=payload.Blocks.Any(xml=>{var block=System.Xml.Linq.XElement.Parse(xml);return block.Value.Trim().Length>0||WordDocuments.ImageReferences(xml).Length>0;});Guard.That(readable,"整题正文为空",409);
            foreach(var asset in payload.Assets.Values)await blobs.Read(asset.ObjectKey,asset.Sha256,ct,16*1024*1024);
            LibraryEdition? after=null;
            if(input.ConfirmBoundary&&!occurrence.Replaceable) {
                Guard.That(!occurrences.Any(o=>o.Id!=occurrenceId&&Math.Max(o.RangeStart,occurrence.RangeStart)<Math.Min(o.RangeEnd,occurrence.RangeEnd)),"本题与其他题正文范围重叠，须重新拆题；可单独保存内容校对",409);
                var temp=Path.GetTempFileName();string[] blocks;try{await File.WriteAllBytesAsync(temp,await blobs.Read(before.DocxKey,before.DocxSha256,ct),ct);blocks=LibraryObjects.Blocks(temp);}finally{File.Delete(temp);}
                Guard.That(occurrence.RangeStart>=0&&occurrence.RangeEnd>occurrence.RangeStart&&occurrence.RangeEnd<=blocks.Length,"题目边界无效，请修正原稿",409);
                var actual=LibraryDocumentRenderer.BlocksSha256(blocks[occurrence.RangeStart..occurrence.RangeEnd]);
                Guard.That(actual==occurrence.BlocksSha256&&actual==LibraryDocumentRenderer.BlocksSha256(payload.Blocks),"题目与当前正文边界不一致，请重新拆题",409);
                after=new LibraryEdition {MaterialId=before.MaterialId,Number=before.Number+1,ParentEditionId=before.Id,ActorStaffId=access.User.Id,ActorName=access.User.Name,
                    RequestId=Guid.NewGuid(),RequestHash=LibraryObjects.Sha(Json.Write(new{id,occurrenceId,input,actor=access.User.Id})),Title=before.Title,OriginalKey=before.OriginalKey,OriginalSha256=before.OriginalSha256,
                    DocxKey=before.DocxKey,DocxSha256=before.DocxSha256,PdfKey=before.PdfKey,PdfSha256=before.PdfSha256,
                    OccurrencesJson=Json.Write(occurrences.Select(o=>o.Id==occurrenceId?o with {Replaceable=true,Reasons=[]}:o))};
            }
            // Validate the appointment again immediately before the short write transaction.
            await CentralResearchWorkbench.Require(main,access,ct);var now=Clock.Now;
            var evidence=Json.Write(new{kind="central-material-review",editionId=id,occurrenceId,sourceHash=before.OriginalSha256,payloadHash=question.PayloadSha256,input.ConfirmContent,input.ConfirmBoundary,note=input.Note?.Trim(),staffId=access.User.Id,at=now});
            await using var tx=await db.Database.BeginTransactionAsync(ct);
            Guard.That(await db.Heads.Where(h=>h.MaterialId==before.MaterialId&&h.CurrentEditionId==id&&h.Revision==input.Revision).ExecuteUpdateAsync(s=>s.SetProperty(h=>h.Revision,h=>h.Revision+1),ct)==1,"教材已有更新，请刷新",409);
            Guard.That(await db.Canonicals.Where(q=>q.Id==question.Id&&q.ReviewRevision==input.ReviewRevision).ExecuteUpdateAsync(s=>s.SetProperty(q=>q.ReviewState,"reviewed").SetProperty(q=>q.ReviewRevision,input.ReviewRevision+1).SetProperty(q=>q.ReviewedBy,(Guid?)access.User.Id).SetProperty(q=>q.ReviewedAt,(DateTimeOffset?)now).SetProperty(q=>q.ReviewEvidenceJson,evidence),ct)==1,"题目已被其他人校对，请刷新",409);
            if(after!=null){db.Editions.Add(after);await db.SaveChangesAsync(ct);await db.Heads.Where(h=>h.MaterialId==before.MaterialId).ExecuteUpdateAsync(s=>s.SetProperty(h=>h.CurrentEditionId,(Guid?)after.Id),ct);}
            db.Audits.Add(new Audit {StaffId=access.User.Id,Action="research.material.question.review:"+occurrenceId,TargetId=after?.Id??id});await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            return new {editionId=after?.Id??id,materialId=before.MaterialId,revision=input.Revision+1};
        });
        app.MapPost("/api/central-research/material-versions/{id:guid}/review-batch", Batch);
    }
    static async Task<object> Batch(Guid id,CentralMaterialBatchReviewInput input,Data main,LibraryEditDb db,Access access,LibraryEditing edit,LibraryObjects blobs,CancellationToken ct) {
        await CentralResearchWorkbench.Require(main,access,ct);
        Guard.That(input.ConfirmContent && input.Revision>0 && input.Questions is {Length:>0 and <=50} && (input.Note?.Length??0)<=1000,"请选中1至50道已核对的题目并确认内容");
        var requested=input.Questions!;
        Guard.That(requested.All(q=>q.ReviewRevision>=0) && requested.Select(q=>q.OccurrenceId).Distinct().Count()==requested.Length,"题目选择重复或版本无效");
        var before=await edit.Edition(id,ct);var head=await db.Heads.AsNoTracking().SingleAsync(h=>h.MaterialId==before.MaterialId,ct);
        Guard.That(head.CurrentEditionId==id && head.Revision==input.Revision,"教材已有更新，请刷新后校对",409);
        var occurrences=LibraryEditing.Occurrences(before);var ids=requested.Select(q=>q.OccurrenceId).ToHashSet();var selected=occurrences.Where(o=>ids.Contains(o.Id)).ToArray();
        Guard.That(selected.Length==ids.Count,"所选题目不属于当前教材版本",404);
        var canonicalIds=selected.Select(o=>o.CanonicalId).Distinct().ToArray();var canonicals=await db.Canonicals.AsNoTracking().Where(q=>canonicalIds.Contains(q.Id)).ToDictionaryAsync(q=>q.Id,ct);
        var payloads=new Dictionary<string,CanonicalPayload>();var assets=new HashSet<string>();
        foreach(var occurrence in selected) {
            var question=canonicals.GetValueOrDefault(occurrence.CanonicalId)??throw new ApiException(409,occurrence.Label+"：题目正文缺失，本批未保存");
            Guard.That(question.ReviewRevision==requested.Single(q=>q.OccurrenceId==occurrence.Id).ReviewRevision,occurrence.Label+"：校对记录已更新，本批未保存，请刷新",409);
            if(payloads.ContainsKey(question.Id))continue;
            var payload=await blobs.Payload(question,ct);payloads.Add(question.Id,payload);
            Guard.That(payload.Blocks.Length>0 && payload.Blocks.All(b=>!string.IsNullOrWhiteSpace(b)) && payload.Blocks.Any(xml=>System.Xml.Linq.XElement.Parse(xml).Value.Trim().Length>0||WordDocuments.ImageReferences(xml).Length>0),occurrence.Label+"：题目正文为空，本批未保存",409);
            foreach(var asset in payload.Assets.Values)if(assets.Add(asset.ObjectKey+":"+asset.Sha256))await blobs.Read(asset.ObjectKey,asset.Sha256,ct,16*1024*1024);
        }
        var boundaries=input.ConfirmBoundary?selected.Where(o=>!o.Replaceable).ToArray():[];
        if(boundaries.Length>0) {
            foreach(var occurrence in boundaries)Guard.That(!occurrences.Any(o=>o.Id!=occurrence.Id && Math.Max(o.RangeStart,occurrence.RangeStart)<Math.Min(o.RangeEnd,occurrence.RangeEnd)),occurrence.Label+"：正文范围重叠，需要重新拆题；本批未保存，可仅确认内容",409);
            var temp=Path.GetTempFileName();string[] blocks;try{await File.WriteAllBytesAsync(temp,await blobs.Read(before.DocxKey,before.DocxSha256,ct),ct);blocks=LibraryObjects.Blocks(temp);}finally{File.Delete(temp);}
            foreach(var occurrence in boundaries) {
                Guard.That(occurrence.RangeStart>=0 && occurrence.RangeEnd>occurrence.RangeStart && occurrence.RangeEnd<=blocks.Length,occurrence.Label+"：边界无效，本批未保存",409);
                var actual=LibraryDocumentRenderer.BlocksSha256(blocks[occurrence.RangeStart..occurrence.RangeEnd]);
                Guard.That(actual==occurrence.BlocksSha256 && actual==LibraryDocumentRenderer.BlocksSha256(payloads[occurrence.CanonicalId].Blocks),occurrence.Label+"：正文边界不一致，需要重新拆题；本批未保存",409);
            }
        }
        LibraryEdition? after=boundaries.Length==0?null:new LibraryEdition {MaterialId=before.MaterialId,Number=before.Number+1,ParentEditionId=before.Id,ActorStaffId=access.User.Id,ActorName=access.User.Name,
            RequestId=Guid.NewGuid(),RequestHash=LibraryObjects.Sha(Json.Write(new{id,input,actor=access.User.Id})),Title=before.Title,OriginalKey=before.OriginalKey,OriginalSha256=before.OriginalSha256,
            DocxKey=before.DocxKey,DocxSha256=before.DocxSha256,PdfKey=before.PdfKey,PdfSha256=before.PdfSha256,
            OccurrencesJson=Json.Write(occurrences.Select(o=>ids.Contains(o.Id)?o with{Replaceable=true,Reasons=[]}:o))};
        await CentralResearchWorkbench.Require(main,access,ct);var now=Clock.Now;
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        Guard.That(await db.Heads.Where(h=>h.MaterialId==before.MaterialId && h.CurrentEditionId==id && h.Revision==input.Revision).ExecuteUpdateAsync(s=>s.SetProperty(h=>h.Revision,h=>h.Revision+1),ct)==1,"教材已有更新，本批未保存，请刷新",409);
        foreach(var question in canonicals.Values.OrderBy(q=>q.Id,StringComparer.Ordinal)) {
            var evidence=Json.Write(new{kind="central-material-batch-review",editionId=id,occurrenceIds=selected.Where(o=>o.CanonicalId==question.Id).Select(o=>o.Id),sourceHash=before.OriginalSha256,payloadHash=question.PayloadSha256,input.ConfirmContent,input.ConfirmBoundary,note=input.Note?.Trim(),staffId=access.User.Id,at=now});
            Guard.That(await db.Canonicals.Where(q=>q.Id==question.Id && q.ReviewRevision==question.ReviewRevision).ExecuteUpdateAsync(s=>s.SetProperty(q=>q.ReviewState,"reviewed").SetProperty(q=>q.ReviewRevision,question.ReviewRevision+1).SetProperty(q=>q.ReviewedBy,(Guid?)access.User.Id).SetProperty(q=>q.ReviewedAt,(DateTimeOffset?)now).SetProperty(q=>q.ReviewEvidenceJson,evidence),ct)==1,"题目已被其他人校对，本批未保存，请刷新",409);
        }
        if(after!=null){db.Editions.Add(after);await db.SaveChangesAsync(ct);await db.Heads.Where(h=>h.MaterialId==before.MaterialId).ExecuteUpdateAsync(s=>s.SetProperty(h=>h.CurrentEditionId,(Guid?)after.Id),ct);}
        db.Audits.AddRange(selected.Select(o=>new Audit{StaffId=access.User.Id,Action="research.material.question.review:"+o.Id,TargetId=after?.Id??id}));
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        return new{editionId=after?.Id??id,materialId=before.MaterialId,revision=input.Revision+1,reviewedCount=selected.Length};
    }

}
