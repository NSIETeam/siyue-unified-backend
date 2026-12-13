using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
namespace Siyue;

public record RegionUndoInput(int Revision, int EditRevision);
public record RegionQuestionState(Guid Id, int Order, string Label, string Family, string BlocksJson, string IssuesJson, bool HalfPage);
public record RegionUndoReceipt(int Version, Guid HandoutId, Guid StaffId, int EditRevision, RegionQuestionState Before, Guid[] BeforeOrder, Guid[] AddedIds, string AfterShape, string Mode);
public static class PdfRegionUndo
{
    const string Saved = "handout.regions.saved.";
    const string Undone = "handout.regions.undo.";
    public static RegionQuestionState Capture(Question q) => new(q.Id,q.Order,q.Label,q.Family,q.BlocksJson,q.IssuesJson,q.HalfPage);
    // Preview generation updates HalfPage asynchronously; it is not an edit.
    public static string Shape(IEnumerable<Question> questions) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json.Write(questions.OrderBy(q=>q.Order).Select(q=>new {q.Id,q.Order,q.Label,q.Family,q.BlocksJson})))));
    static string Key(Guid id,int revision) => $"handouts/{id}/region-undo/{revision}.json";
    public static async Task Save(Data db,IObjects objects,Guid id,Guid staff,int revision,RegionQuestionState before,Guid[] order,List<Question> after,string mode,CancellationToken ct)
    {
        var receipt=new RegionUndoReceipt(1,id,staff,revision,before,order,after.Select(q=>q.Id).Except(order).ToArray(),Shape(after),mode);
        await using var stream=new MemoryStream(Encoding.UTF8.GetBytes(Json.Write(receipt)));
        await objects.Put(Key(id,revision),stream,"application/json",ct);
        db.Audits.Add(new Audit{StaffId=staff,TargetId=id,Action=Saved+revision});
    }
    static async Task<int?> Latest(Data db,Guid id,CancellationToken ct)
    {
        var actions=await db.Audits.Where(a=>a.TargetId==id&&(a.Action.StartsWith(Saved)||a.Action.StartsWith(Undone))).Select(a=>a.Action).ToArrayAsync(ct);
        var undone=actions.Where(a=>a.StartsWith(Undone)).Select(a=>int.Parse(a[Undone.Length..])).ToHashSet();
        return actions.Where(a=>a.StartsWith(Saved)).Select(a=>int.Parse(a[Saved.Length..])).Where(r=>!undone.Contains(r)).Cast<int?>().Max();
    }
    static async Task<RegionUndoReceipt> Read(IObjects objects,Guid id,int revision,CancellationToken ct)
    {
        await using var stream=await objects.Get(Key(id,revision),ct);
        var receipt=await System.Text.Json.JsonSerializer.DeserializeAsync<RegionUndoReceipt>(stream,Json.Options,ct);
        Guard.That(receipt is {Version:1}&&receipt.HandoutId==id&&receipt.EditRevision==revision,"撤销记录不完整，原稿仍保留",409);
        return receipt!;
    }
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/handouts/{id:guid}/regions/history",async(Guid id,Data db,Access a,IObjects objects,CancellationToken ct)=>{
            var h=await a.Handout(id);var lecture=await a.Lecture(h.LectureId);
            if(a.User.Role!="admin"&&!lecture.ClassId.HasValue&&!await a.OwnsCourse(lecture.CourseId))return Results.Ok(new{revision=h.Revision,last=(object?)null});
            var latest=await Latest(db,id,ct);
            if(latest==null)return Results.Ok(new{revision=h.Revision,last=(object?)null});
            var receipt=await Read(objects,id,latest.Value,ct);
            var questions=await db.Questions.Where(q=>q.HandoutId==id).OrderBy(q=>q.Order).ToListAsync(ct);
            var canUndo=h.State=="draft"&&Shape(questions)==receipt.AfterShape;
            return Results.Ok(new{revision=h.Revision,last=new{editRevision=latest.Value,label=receipt.Before.Label,mode=receipt.Mode,canUndo,reason=canUndo?"":h.State!="draft"?"讲义已发布，不能撤销":"后续题目内容已修改，不能覆盖后续修改"}});
        });
        app.MapPost("/api/handouts/{id:guid}/regions/undo",async(Guid id,RegionUndoInput r,Data db,Access a,IObjects objects,CancellationToken ct)=>{
            var h=await a.Handout(id);await a.WriteLecture(h.LectureId);Guard.That(h.State=="draft","已发布讲义不能撤销框选",409);
            await using var tx=await db.Database.BeginTransactionAsync(ct);
            Guard.That(await db.Handouts.Where(x=>x.Id==id&&x.State=="draft"&&x.Revision==r.Revision).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Revision,r.Revision+1),ct)==1,"讲义已被修改，请刷新后再撤销",409);
            Guard.That(await Latest(db,id,ct)==r.EditRevision,"请先撤销最近一次框选，或刷新操作记录",409);
            var receipt=await Read(objects,id,r.EditRevision,ct);
            var questions=await db.Questions.Where(q=>q.HandoutId==id).OrderBy(q=>q.Order).ToListAsync(ct);
            Guard.That(Shape(questions)==receipt.AfterShape,"后续题目内容已修改，撤销会覆盖后续修改，请先处理最近的操作",409);
            Guard.That(!await db.WrongQuestions.AnyAsync(w=>receipt.AddedIds.Contains(w.QuestionId),ct),"拆出的题目已用于错题记录，不能直接撤销",409);
            var original=questions.Single(q=>q.Id==receipt.Before.Id);
            await db.QuestionAssets.Where(a=>receipt.AddedIds.Contains(a.QuestionId)).ExecuteDeleteAsync(ct);
            db.Questions.RemoveRange(questions.Where(q=>receipt.AddedIds.Contains(q.Id)));
            original.Label=receipt.Before.Label;original.Family=receipt.Before.Family;original.BlocksJson=receipt.Before.BlocksJson;original.IssuesJson=receipt.Before.IssuesJson;original.HalfPage=receipt.Before.HalfPage;
            original.Confirmed=false;original.PreviewsJson="[]";original.Revision++;
            for(var i=0;i<receipt.BeforeOrder.Length;i++)questions.Single(q=>q.Id==receipt.BeforeOrder[i]).Order=i+1;
            await db.SaveChangesAsync(ct);await WordDocuments.SyncAssets(db,original);
            db.Work.Add(new WorkItem{Kind="previews",EntityId=id});
            db.Audits.Add(new Audit{StaffId=a.User.Id,TargetId=id,Action=Undone+r.EditRevision});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            return Results.Ok(new{revision=r.Revision+1,restoredLabel=original.Label});
        });
    }
}
