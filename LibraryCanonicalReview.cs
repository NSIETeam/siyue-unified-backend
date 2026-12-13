using Microsoft.EntityFrameworkCore;
namespace Siyue;
// Offline reviewed-maintenance entry. No HTTP route accepts arbitrary approval evidence.
// Body identity, payload, searchable text, and original identity evidence are never changed here.
public sealed class LibraryCanonicalReview(LibraryEditDb db,Data main) {
    public async Task SetReview(string canonicalId,int expectedRevision,string state,string evidenceJson,Actor actor,CancellationToken ct) {
        Guard.That(actor.Role=="admin"&&await main.Staff.AnyAsync(x=>x.Id==actor.Id&&x.Enabled&&x.Role=="admin",ct),"题目审核需要启用的管理员身份",403);
        Guard.That(state is "reviewed" or "pending" or "rejected","审核状态无效");
        Guard.That(evidenceJson.Length is >2 and <=200000,"需要填写具体审核证据");_ = Json.Read<System.Text.Json.JsonElement>(evidenceJson);
        Guard.That(canonicalId.Length==64&&canonicalId.All(Uri.IsHexDigit),"规范题标识无效");
        var now=Clock.Now;await using var tx=await db.Database.BeginTransactionAsync(ct);
        var changed=await db.Canonicals.Where(x=>x.Id==canonicalId&&x.ReviewRevision==expectedRevision).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.ReviewState,state).SetProperty(x=>x.ReviewRevision,expectedRevision+1).SetProperty(x=>x.ReviewedBy,actor.Id).SetProperty(x=>x.ReviewedAt,now).SetProperty(x=>x.ReviewEvidenceJson,evidenceJson),ct);
        Guard.That(changed==1,"题目审核状态已变更，请刷新后重试",409);
        db.Audits.Add(new(){StaffId=actor.Id,Action="library.question.review:"+canonicalId+":"+state,TargetId=new Guid(Convert.FromHexString(canonicalId[..32]))});await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
    }
}
