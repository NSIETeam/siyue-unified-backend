using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Xml.Linq;

namespace Siyue;

// One confirmed binding per teacher's local profile. A matching name is never an identity.
public sealed class ProfileBinding : Entity
{
    public Guid StaffId { get; set; }
    public string ProfileKey { get; set; } = "";
    public Guid StudentId { get; set; }
    public Guid CourseId { get; set; }
}

// Immutable question occurrence. Never copy the answer sheet, student answer or share URL.
public sealed class AssessmentItem : Entity
{
    public Guid BindingId { get; set; }
    public string PaperId { get; set; } = "";
    public string Revision { get; set; } = "";
    public string Title { get; set; } = "";
    public string Number { get; set; } = "";
    public string Prompt { get; set; } = "";
    public decimal Full { get; set; }
    public decimal Got { get; set; }
    public string? TopicKey { get; set; }
}

public static class AssessmentBridge
{
    public sealed record Selection(string Revision, Guid StudentId, Guid CourseId, string[] Numbers);
    sealed record Source(string Student, string StudentName, string Title, string Verdicts, string Version);
    sealed record Item(string N, string Prompt, decimal Full, decimal Got, string? TopicId);
    sealed record Review(string Revision, Source Paper, ProfileBinding? Binding, Item[] Items, string[] Corrected);

    internal static void Configure(ModelBuilder b)
    {
        var bindings = b.Entity<ProfileBinding>();
        bindings.HasIndex(x => new { x.StaffId, x.ProfileKey }).IsUnique();
        bindings.HasOne<Staff>().WithMany().HasForeignKey(x => x.StaffId).OnDelete(DeleteBehavior.Restrict);
        bindings.HasOne<Student>().WithMany().HasForeignKey(x => x.StudentId).OnDelete(DeleteBehavior.Restrict);
        bindings.HasOne<Course>().WithMany().HasForeignKey(x => x.CourseId).OnDelete(DeleteBehavior.Restrict);
        var items = b.Entity<AssessmentItem>();
        items.HasIndex(x => new { x.BindingId, x.PaperId, x.Revision, x.Number }).IsUnique();
        items.HasOne<ProfileBinding>().WithMany().HasForeignKey(x => x.BindingId).OnDelete(DeleteBehavior.Restrict);
        var events = b.Entity<LearningEvent>();
        events.Property(x => x.HandoutQuestionId).HasColumnName("QuestionId");
        events.HasIndex(x => new { x.AssessmentItemId, x.StudentId, x.RequestKey }).IsUnique();
        events.HasOne<AssessmentItem>().WithMany().HasForeignKey(x => x.AssessmentItemId).OnDelete(DeleteBehavior.Restrict);
        events.ToTable(t => t.HasCheckConstraint("CK_LearningEvents_Source",
            "(\"QuestionId\" IS NULL) <> (\"AssessmentItemId\" IS NULL)"));
    }

    public static void Map(WebApplication app)
    {
        var v1 = app.MapGroup("/api/v1");
        v1.MapGet("/roster", async (Data db, Access access, CancellationToken ct) => {
            var user = access.User;
            Guard.That(user.Role is "teacher" or "admin", "需要教师账号", 403);
            return await (from assignment in db.Assignments
                join c in db.Classes on assignment.ClassId equals c.Id
                join course in db.Courses on assignment.CourseId equals course.Id
                join s in db.Students on c.Id equals s.ClassId
                where (user.Role == "admin" || assignment.StaffId == user.Id) && !course.Retired
                select new { studentId=s.Id, studentName=s.Name, classId=c.Id, className=c.Name,
                    courseId=course.Id, courseName=course.Name }).Distinct().OrderBy(x=>x.className)
                .ThenBy(x=>x.studentName).ThenBy(x=>x.courseName).ToListAsync(ct);
        });
        if (!app.Configuration.GetValue<bool>("Assessment:Enabled")) return;
        v1.MapGet("/assessments/{id}/review", async (string id, Data db, Access a, CancellationToken ct) => {
            var review = await Load(db, a, id, false, ct);
            var binding = review.Binding is { } b ? await (
                from student in db.Students join c in db.Classes on student.ClassId equals c.Id
                from course in db.Courses where student.Id == b.StudentId && course.Id == b.CourseId
                select new {studentId=student.Id, studentName=student.Name, classId=c.Id, className=c.Name,
                    courseId=course.Id, courseName=course.Name}).SingleAsync(ct) : null;
            return new {review.Revision, review.Paper.StudentName, binding, review.Items, review.Corrected};
        });
        v1.MapPost("/assessments/{id}/wrongs", Confirm);
        v1.MapPost("/assessments/{id}/corrections", Correct);
    }

    static async Task<Review> Load(Data db, Access access, string id, bool writing, CancellationToken ct)
    {
        Guard.That(db.Database.IsNpgsql(), "诊断联动需使用统一 PostgreSQL 库", 503);
        var actor=access.User;
        Guard.That(actor.Role is "admin" or "teacher", "需要教师账号", 403);
        Guard.That(id.Length is >0 and <=120, "试卷编号无效");
        var staff = actor.Id.ToString();
        // Lock the live grade row during confirmation so regrading and deletion cannot race import.
        FormattableString sql = $"""
            SELECT student AS "Student",student_name AS "StudentName",title AS "Title",verdicts AS "Verdicts",xmin::text AS "Version"
            FROM diagnostics.paper WHERE id={id} AND staff={staff} AND status='done'
            """;
        if (writing) sql = System.Runtime.CompilerServices.FormattableStringFactory.Create(
            sql.Format + " FOR UPDATE",sql.GetArguments());
        var paper = (await db.Database.SqlQuery<Source>(sql).ToListAsync(ct)).SingleOrDefault()
            ?? throw new ApiException(404,"未找到已确认的试卷");
        Guard.That(!string.IsNullOrWhiteSpace(paper.Student) && paper.Student != "未命名", "请先为试卷选择独立学生档案", 422);
        // Two distinct papers can be confirmed concurrently against the same new profile.
        if (writing) await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({staff + ":" + paper.Student},0))",ct);
        var binding=await db.ProfileBindings.SingleOrDefaultAsync(b=>b.StaffId==actor.Id && b.ProfileKey==paper.Student,ct);
        if (binding != null) await StudentHistory.StudentScope(binding.StudentId,binding.CourseId,db,access);
        var revision=Secrets.Hash(Json.Write(new { id, staff, paper.Student, paper.Title, paper.Verdicts, paper.Version }));
        var items=new List<Item>();
        var seen=new HashSet<string>();
        var fullMarks = new HashSet<string>();
        try {
            using var json=JsonDocument.Parse(paper.Verdicts);
            Guard.That(json.RootElement.ValueKind==JsonValueKind.Array && json.RootElement.GetArrayLength()<=200,"判题数据格式有误",422);
            foreach (var row in json.RootElement.EnumerateArray()) {
                string Field(string name) => row.TryGetProperty(name,out var f) && f.ValueKind==JsonValueKind.String ? f.GetString()!.Trim() : "";
                Guard.That(row.ValueKind==JsonValueKind.Object,"判题数据格式有误",422);
                var n=Field("n");
                Guard.That(n.Length is >0 and <=12 && seen.Add(n),"判题题号缺失或重复",422);
                if (row.TryGetProperty("needsReview",out var pending) && pending.ValueKind==JsonValueKind.True) continue;
                if (!row.TryGetProperty("full",out var f) || f.ValueKind!=JsonValueKind.Number || !f.TryGetDecimal(out var full) || full is <=0 or >200 ||
                    !row.TryGetProperty("got",out var g) || g.ValueKind!=JsonValueKind.Number || !g.TryGetDecimal(out var got) || got<0 || got>full) continue;
                if (got==full) { fullMarks.Add(n); continue; }
                var prompt=Field("prompt");
                // Do not generate a blank student booklet from an old score-only paper.
                if (prompt.Length is 0 or >3000) continue;
                items.Add(new(n,prompt,full,got,Field("topicId")));
            }
        } catch (JsonException) { throw new ApiException(422,"判题数据格式有误"); }
        // Only propose previously imported numbers whose new result is full marks or removed.
        // A teacher must explicitly confirm; malformed/uncertain scores are never corrections.
        string[] corrected = [];
        if (binding != null) {
            var active = await Active(db,binding.Id,id).Select(x => x.Number).ToListAsync(ct);
            corrected = active.Where(n => !seen.Contains(n) || fullMarks.Contains(n)).Distinct().Order().ToArray();
        }
        return new(revision,paper,binding,items.ToArray(),corrected);
    }

    static IQueryable<AssessmentItem> Active(Data db, Guid binding, string paper) =>
        db.AssessmentItems.AsNoTracking().Where(x=>x.BindingId==binding && x.PaperId==paper &&
            !db.LearningEvents.Any(e=>e.AssessmentItemId==x.Id && e.Kind=="correction"));

    static void Retire(Data db, Guid old, Student student, Guid course, Guid staff, string revision)
    {
        db.LearningEvents.Add(new LearningEvent {StudentId=student.Id,ClassId=student.ClassId,CourseId=course,
            RecordedBy=staff,AssessmentItemId=old,State="unmarked",Kind="correction",RequestKey="superseded:"+revision});
        db.Audits.Add(new Audit {StaffId=staff,Action="assessment.correct",TargetId=old});
    }

    static async Task<IResult> Correct(string id, Selection input, Data db, Access a, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var review = await Load(db,a,id,true,ct);
        var binding = review.Binding ?? throw new ApiException(409,"尚未绑定学生");
        Guard.That(review.Revision==input.Revision && binding.StudentId==input.StudentId && binding.CourseId==input.CourseId,
            "评分或绑定已更新，请重新确认",409);
        Guard.That(input.Numbers.Length>0 && input.Numbers.Length==input.Numbers.Distinct().Count() &&
            input.Numbers.All(n=>review.Corrected.Contains(n)), "更正题号已变化，请重新核对",409);
        var student = await StudentHistory.StudentScope(binding.StudentId,binding.CourseId,db,a);
        var oldIds = await Active(db,binding.Id,id).Where(x=>input.Numbers.Contains(x.Number)).Select(x=>x.Id).ToListAsync(ct);
        foreach (var old in oldIds) Retire(db,old,student,binding.CourseId,a.User.Id,review.Revision);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new {count=oldIds.Count});
    }

    static async Task<IResult> Confirm(string id, Selection input, Data db, Access a, CancellationToken ct)
    {
        Guard.That(input.Numbers is {Length:>0 and <=200} && input.Numbers.Distinct().Count()==input.Numbers.Length,"请选择不重复的失分题");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var review=await Load(db,a,id,true,ct);
        Guard.That(review.Revision==input.Revision,"试卷评分已更新，请重新确认",409);
        var selected=review.Items.Where(x=>input.Numbers.Contains(x.N)).ToArray();
        Guard.That(selected.Length==input.Numbers.Length,"只能选择本次已确认、有题干的失分题");
        var student=await StudentHistory.StudentScope(input.StudentId,input.CourseId,db,a);
        var staff=a.User.Id;
        Guard.That(await db.Assignments.AnyAsync(x=>x.ClassId==student.ClassId && x.CourseId==input.CourseId && (a.User.Role=="admin" || x.StaffId==staff),ct)
            && await db.Courses.AnyAsync(x=>x.Id==input.CourseId && !x.Retired,ct),"非授课班级或课程",403);
        var binding=review.Binding;
        if (binding==null) {
            binding=new() {StaffId=staff,ProfileKey=review.Paper.Student,StudentId=student.Id,CourseId=input.CourseId};
            db.ProfileBindings.Add(binding);
            db.Audits.Add(new Audit {StaffId=staff,Action="assessment.bind",TargetId=binding.Id});
        }
        Guard.That(binding.StudentId==student.Id && binding.CourseId==input.CourseId,"档案已关联其他学生或课程",409);
        var existing=await Active(db,binding.Id,id).ToListAsync(ct);
        foreach (var item in selected) {
            var previous=existing.Where(x=>x.Number==item.N).ToList();
            if (previous.Any(x=>x.Revision==review.Revision ||
                x.Prompt==item.Prompt && x.Full==item.Full && x.Got==item.Got && x.TopicKey==item.TopicId)) continue;
            var source=new AssessmentItem {BindingId=binding.Id,PaperId=id,Revision=review.Revision,Title=review.Paper.Title,
                Number=item.N,Prompt=item.Prompt,Full=item.Full,Got=item.Got,TopicKey=item.TopicId};
            db.AssessmentItems.Add(source);
            db.LearningEvents.Add(new LearningEvent {StudentId=student.Id,ClassId=student.ClassId,CourseId=input.CourseId,
                RecordedBy=staff,AssessmentItemId=source.Id,State="wrong",Kind="assessment",RequestKey="assessment:"+review.Revision});
            foreach (var old in previous) Retire(db,old.Id,student,input.CourseId,staff,review.Revision);
            db.Audits.Add(new Audit {StaffId=staff,Action="assessment.wrong",TargetId=source.Id});
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new {count=selected.Length});
    }

    // Only pass IDs from an authorized history selection or a server-created variant job.
    // Assessment questions are projections, never EF inserts into a fabricated handout.
    internal static async Task<List<Question>> SourceQuestions(Data db, Guid[] ids, CancellationToken ct)
    {
        var questions = await db.Questions.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        var missing = ids.Except(questions.Select(q => q.Id)).ToArray();
        if (missing.Length == 0) return questions;
        var items = await db.AssessmentItems.AsNoTracking().Where(x => missing.Contains(x.Id) &&
            !db.LearningEvents.Any(e => e.AssessmentItemId == x.Id && e.Kind == "correction")).ToListAsync(ct);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        foreach (var item in items) {
            var blocks = item.Prompt.Split('\n').Select(line => new ContentBlock(
                new XElement(w+"p", new XElement(w+"r", new XElement(w+"t",line))).ToString(),line,"text")).ToArray();
            questions.Add(new Question { Id=item.Id, Label=item.Number, Revision=1, Confirmed=true, BlocksJson=Json.Write(blocks) });
        }
        Guard.That(questions.Count == ids.Distinct().Count(), "原题已变更，请重新选择错题", 409);
        return questions;
    }
}
