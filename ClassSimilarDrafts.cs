using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace Siyue;

public sealed class ClassSimilarDraft : Entity
{
    public Guid ClassId { get; set; }
    public Guid CourseId { get; set; }
    public Guid QuestionId { get; set; }
    public int QuestionRevision { get; set; }
    public int Revision { get; set; }
    public string State { get; set; } = "queued";
    public string? Error { get; set; }
    public string PayloadJson { get; set; } = "{}";
}

internal static class ClassSimilarDrafts
{
    internal const string WorkKind = "class-similar-draft";
    const int PendingLimit = 6;

    internal sealed record PlanInput(Guid[] StudentIds, Guid[]? QuestionIds = null, bool Enqueue = false);
    internal sealed record ReviewInput(int Revision, VariantQuestion? Item, bool Reviewed);
    sealed record Missing(Question Question, int Students, ClassSimilarDraft? Draft);

    internal static void Map(WebApplication app)
    {
        var path = "/api/class-sessions/{sessionId:guid}/similar-drafts";
        app.MapPost(path, Plan);
        app.MapGet(path + "/{id:guid}", async (Guid sessionId, Guid id, Data db,
            Access access, Files files, CancellationToken ct) => {
            var (draft, question) = await Scope(sessionId, id, db, access, ct);
            var previews = new List<string>();
            foreach (var key in Json.Read<string[]>(question.PreviewsJson))
                previews.Add(await files.Grant(key, "image/png", "题目.png", access.User.Id,
                    classId: draft.ClassId, courseId: draft.CourseId));
            var original = new { question.Id, question.Label, previews,
                text = string.Join('\n', Json.Read<ContentBlock[]>(question.BlocksJson).Select(x => x.Text)) };
            var payload = Json.Read<VariantPayload>(draft.PayloadJson);
            return new { draft.Id, draft.State, draft.Error, draft.Revision, original,
                item = payload.Items.SingleOrDefault(), payload.NeedsAnswerCheck };
        });
        app.MapPut(path + "/{id:guid}", Approve);
        app.MapPost(path + "/{id:guid}/retry", Retry);
    }

    static async Task<object> Plan(Guid sessionId, PlanInput input, Data db, Access access,
        SimilarQuestionBank bank, LearningModelSettings models, CancellationToken ct)
    {
        var session = await ClassSessions.Scope(sessionId, db, access);
        Guard.That(input.StudentIds is { Length: >0 and <=100 } &&
            input.StudentIds.Distinct().Count() == input.StudentIds.Length, "请选择有错题的学生");
        var marks = await db.ClassSessionMarks.AsNoTracking().Where(m => m.ClassSessionId == sessionId &&
            input.StudentIds.Contains(m.StudentId) && db.Students.Any(s => s.Id == m.StudentId && s.ClassId == session.ClassId))
            .ToDictionaryAsync(m => m.StudentId, m => Json.Read<Guid[]>(m.WrongIdsJson), ct);
        Guard.That(marks.Count == input.StudentIds.Length, "学生不属于该课次", 403);
        if (input.QuestionIds != null) Guard.That(input.StudentIds.Length == 1 &&
            input.QuestionIds is { Length: >0 and <=500 } && input.QuestionIds.Distinct().Count() == input.QuestionIds.Length &&
            input.QuestionIds.All(marks[input.StudentIds[0]].Contains), "请选择已登记的错题", 403);

        var picked = marks.ToDictionary(x => x.Key, x => input.QuestionIds ?? x.Value);
        var ids = picked.Values.SelectMany(x => x).Distinct().ToArray();
        var actual = await db.Questions.AsNoTracking().Where(q => q.HandoutId == session.HandoutId && ids.Contains(q.Id))
            .OrderBy(q => q.Order).ToArrayAsync(ct);
        var found = await bank.Recommend(db, actual.Select(q =>
            new QuestionSnapshot(q.Id, q.HandoutId, q.Label, "", q.BlocksJson, q.HalfPage)), ct);
        var reviewed = await SimilarQuestionBank.ReviewedForPrint(db, session.ClassId, session.CourseId, input.StudentIds, actual, ct);

        var available = 0;
        var need = new Dictionary<Guid,int>();
        var practices = new List<(Guid Student, SimilarPracticeSnapshot Practice)>();
        foreach (var (studentId, wrong) in picked.OrderBy(x => x.Key)) {
            var selected = actual.Where(q => wrong.Contains(q.Id)).Select(q => q.Id).ToArray();
            var practice = SimilarQuestionBank.Select(selected, found, reviewed[studentId], actual);
            practices.Add((studentId, practice));
            if (practice.Items.Length > 0) available++;
            foreach (var id in selected.Except(practice.Items.Select(i => i.OriginalId)))
                need[id] = need.GetValueOrDefault(id) + 1;
        }

        var drafts = await Current(db, session.ClassId, session.CourseId, actual, ct);
        var missing = actual.Where(q => need.ContainsKey(q.Id)).Select(q => new Missing(q, need[q.Id], drafts.GetValueOrDefault(q.Id)))
            .OrderByDescending(m => m.Students).ThenBy(m => m.Question.Order).ToArray();
        if (input.Enqueue && missing.Any(m => m.Draft == null && m.Question.Confirmed))
            drafts = await Queue(session, actual, missing, db, access, models, ct);

        var selectionVersion = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            Json.Write(practices.Select(x => new { x.Student, x.Practice })))));
        return new { availableStudents = available, selectionVersion, missing = missing.Select(m => {
            var draft = drafts.GetValueOrDefault(m.Question.Id);
            return new { questionId = m.Question.Id, m.Question.Label, affectedStudents = m.Students,
                draftId = draft?.Id, state = draft?.State ?? (m.Question.Confirmed ? "missing" : "unconfirmed"),
                error = draft?.Error };
        }) };
    }

    static async Task<Dictionary<Guid,ClassSimilarDraft>> Queue(ClassSession session, Question[] originals,
        Missing[] missing, Data db, Access access, LearningModelSettings models, CancellationToken ct)
    {
        var config = await models.ResolveMiMo(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialize requests for one class so two teachers opening the same print
        // screen cannot reserve two model jobs for a single source revision.
        await LockClass(db, session.ClassId, ct);
        var drafts = await Current(db, session.ClassId, session.CourseId, originals, ct);
        var available = PendingLimit - await db.ClassSimilarDrafts.CountAsync(x => x.ClassId == session.ClassId &&
            (x.State == "queued" || x.State == "processing"), ct);
        foreach (var m in missing.Where(m => m.Question.Confirmed && !drafts.ContainsKey(m.Question.Id)).Take(Math.Max(0, available))) {
            var q = m.Question;
            var payload = new VariantPayload([q.Id], 1, [], new Dictionary<Guid,int> { [q.Id] = q.Revision }, true);
            var draft = new ClassSimilarDraft { Id = Identity(session.ClassId, session.CourseId, q),
                ClassId = session.ClassId, CourseId = session.CourseId, QuestionId = q.Id, QuestionRevision = q.Revision,
                PayloadJson = Json.Write(payload), State = config != null ? "queued" : "failed",
                Error = config == null ? "共享 MiMo 暂不可用，可手动录入相似题" : null };
            drafts.Add(q.Id, draft);
            db.ClassSimilarDrafts.Add(draft);
            if (config != null) db.Work.Add(new WorkItem { Kind = WorkKind, EntityId = draft.Id });
            db.Audits.Add(new Audit { StaffId = access.User.Id, Action = "class-similar.request", TargetId = draft.Id });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return drafts;
    }

    static async Task<IResult> Approve(Guid sessionId, Guid id, ReviewInput input, Data db, Access access, CancellationToken ct)
    {
        var (draft, q) = await Scope(sessionId, id, db, access, ct);
        if (draft.State == "approved")
            return Results.Ok(new { draft.Id, draft.State });
        Guard.That(draft.State is "draft" or "failed", "补题尚在生成", 409);
        Guard.That(input.Reviewed && input.Item != null, "请核对相似题和答案后确认", 422);
        var item = input.Item!;
        LearningSupport.Validate([item], [q.Id], 1);
        var payload = new VariantPayload([q.Id], 1, [item], new Dictionary<Guid,int> { [q.Id] = q.Revision });
        await LearningSupport.ValidatePrintCopy(payload, db, ct);
        var data = Json.Write(payload);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var approved = await db.ClassSimilarDrafts.Where(d => d.Id == id &&
            (d.State == "draft" || d.State == "failed") && d.Revision == input.Revision &&
            db.Questions.Any(original => original.Id == d.QuestionId && original.Confirmed &&
                original.Revision == d.QuestionRevision))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, "approved").SetProperty(d => d.Error, (string?)null)
                .SetProperty(d => d.PayloadJson, data).SetProperty(d => d.Revision, d => d.Revision + 1), ct);
        Guard.That(approved == 1, "草稿或原题已更新，请刷新后再确认", 409);
        db.Audits.Add(new Audit { StaffId = access.User.Id, Action = "class-similar.approve", TargetId = id });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { draft.Id, state = "approved" });
    }

    static async Task<IResult> Retry(Guid sessionId, Guid id, Data db, Access access, LearningModelSettings models, CancellationToken ct)
    {
        var (draft, _) = await Scope(sessionId, id, db, access, ct);
        Guard.That(await models.ResolveMiMo(ct) != null, "共享 MiMo 暂不可用，可手动录入相似题", 503);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockClass(db, draft.ClassId, ct);
        Guard.That(await db.ClassSimilarDrafts.CountAsync(d => d.ClassId == draft.ClassId &&
            (d.State == "queued" || d.State == "processing"), ct) < PendingLimit, "本班已有补题正在生成，请稍后再试", 429);
        Guard.That(await db.ClassSimilarDrafts.Where(d => d.Id == id && d.State == "failed")
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, "queued").SetProperty(d => d.Error, (string?)null), ct) == 1,
            "当前草稿无需重试", 409);
        db.Work.Add(new WorkItem { Kind = WorkKind, EntityId = id });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Accepted();
    }

    internal static async Task Generate(Guid id, Data db, IObjects objects, LearningModelSettings models,
        IHttpClientFactory clients, CancellationToken ct)
    {
        var draft = await db.ClassSimilarDrafts.FindAsync([id], ct) ?? throw new ApiException(404, "班级补题不存在");
        if (draft.State is "draft" or "approved") return;
        var q = await db.Questions.AsNoTracking().SingleOrDefaultAsync(q =>
            q.Id == draft.QuestionId && q.Revision == draft.QuestionRevision && q.Confirmed, ct);
        Guard.That(q != null, "原题已更新，请重新生成", 409);
        var config = await models.ResolveMiMo(ct);
        Guard.That(config != null, "共享 MiMo 视觉服务暂不可用", 503);
        draft.State = "processing";
        draft.Error = null;
        await db.SaveChangesAsync(ct);
        var sources = await LearningSupport.PrepareVariantSources([q!], objects, ct);
        var payload = Json.Read<VariantPayload>(draft.PayloadJson);
        var verified = VerifiedSequencePractice.Prepare(sources[0]);
        if (verified != null && SimilarQuestionBank.ValidPrintVariant(verified.Item.Question, q!.BlocksJson) &&
            await VerifiedSequencePractice.Verify(verified, sources[0], config!, clients, ct)) {
            payload = payload with { Items = [verified.Item], NeedsAnswerCheck = false };
            await LearningSupport.ValidatePrintCopy(payload, db, ct);
            draft.PayloadJson = Json.Write(payload);
            draft.State = "approved";
            draft.Revision++;
            db.Audits.Add(new Audit { Action = "class-similar.auto", TargetId = id });
            await db.SaveChangesAsync(ct);
            return;
        }
        draft.PayloadJson = Json.Write(await LearningSupport.GeneratePrintDraft(payload, sources, db, config!, clients, ct));
        draft.State = "draft";
        await db.SaveChangesAsync(ct);
    }

    internal static async Task<Dictionary<Guid,ClassSimilarDraft>> Current(Data db, Guid classId, Guid courseId,
        IEnumerable<Question> originals, CancellationToken ct)
    {
        var keys = originals.ToDictionary(q => Identity(classId, courseId, q));
        var ids = keys.Keys.ToArray();
        if (ids.Length == 0) return new();
        var drafts = await db.ClassSimilarDrafts.AsNoTracking().Where(d =>
            ids.Contains(d.Id) && d.ClassId == classId && d.CourseId == courseId).ToArrayAsync(ct);
        return drafts.ToDictionary(d => keys[d.Id].Id);
    }

    static async Task<(ClassSimilarDraft Draft, Question Question)> Scope(Guid sessionId, Guid id,
        Data db, Access access, CancellationToken ct)
    {
        var session = await ClassSessions.Scope(sessionId, db, access);
        var draft = await db.ClassSimilarDrafts.AsNoTracking().SingleOrDefaultAsync(d =>
            d.Id == id && d.ClassId == session.ClassId && d.CourseId == session.CourseId, ct)
            ?? throw new ApiException(404, "本课次没有这份补题");
        var question = await db.Questions.AsNoTracking().SingleOrDefaultAsync(q =>
            q.Id == draft.QuestionId && q.HandoutId == session.HandoutId, ct)
            ?? throw new ApiException(404, "本课次没有这道原题");
        Guard.That(question.Confirmed && question.Revision == draft.QuestionRevision, "原题已更新，请重新生成", 409);
        return (draft, question);
    }

    static Task<int> LockClass(Data db, Guid classId, CancellationToken ct) =>
        db.Classes.Where(c => c.Id == classId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, c => c.Name), ct);

    static Guid Identity(Guid classId, Guid courseId, Question q) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"class-similar:{classId}:{courseId}:{q.Id}:{q.Revision}"))[..16]);
}
