using Microsoft.EntityFrameworkCore;
namespace Siyue;
public record LectureEditInput(string Title, int Sequence, string ExpectedTitle, int ExpectedSequence);
public static class LectureManagement {
    public static void MapLectureManagement(this WebApplication app) {
        app.MapPut("/api/lectures/{id:guid}", async (Guid id, LectureEditInput input, Access access, Data db) => {
            var lecture = await access.WriteLecture(id); var title = Guard.Name(input.Title);
            Guard.That(input.Sequence > 0 && input.Sequence <= 10000, "讲次序号应为 1–10000 的整数");
            await using var tx = await db.Database.BeginTransactionAsync();
            // Serialize numbering changes within a course; preserve lecture and handout IDs.
            await db.Courses.Where(c => c.Id == lecture.CourseId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, c => c.Name));
            Guard.That(!await db.Lectures.AnyAsync(l => l.Id != id && l.CourseId == lecture.CourseId && l.ClassId == lecture.ClassId && l.Sequence == input.Sequence), "此讲次序号已存在，请使用其他序号", 409);
            Guard.That(await db.Lectures.Where(l => l.Id == id && l.Title == input.ExpectedTitle && l.Sequence == input.ExpectedSequence)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Title, title).SetProperty(l => l.Sequence, input.Sequence)) == 1,
                "讲次信息已变化，请刷新后重试", 409);
            db.Audits.Add(new Audit { StaffId = access.User.Id, Action = "lecture.update", TargetId = id });
            await db.SaveChangesAsync(); await tx.CommitAsync(); return Results.NoContent();
        });
        app.MapDelete("/api/lectures/{id:guid}", async (Guid id, string expectedTitle, int expectedSequence, Access access, Data db) => {
            var lecture = await access.WriteLecture(id);
            await using var tx = await db.Database.BeginTransactionAsync();
            Guard.That(await db.Lectures.Where(l => l.Id == id && l.Title == expectedTitle && l.Sequence == expectedSequence)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Archived, true)) == 1,
                "讲次信息已变化，请刷新后重新确认删除", 409);
            var handouts = db.Handouts.Where(h => h.LectureId == id).Select(h => h.Id);
            Guard.That(!await db.Handouts.AnyAsync(h => h.LectureId == id && (h.State == "awaiting-approval" || h.State == "queued" || h.State == "processing")) &&
                !await db.Work.AnyAsync(w => (w.State == "queued" || w.State == "running") &&
                    (handouts.Contains(w.EntityId) || db.Documents.Any(d => d.Id == w.EntityId && (d.LectureId == id || db.ClassSessions.Any(s => s.Id == d.ClassSessionId && handouts.Contains(s.HandoutId)))))),
                "本讲还有待审核或正在处理的任务，请完成后再删除", 409);
            db.Audits.Add(new Audit { StaffId = access.User.Id, Action = "lecture.delete", TargetId = id });
            await db.SaveChangesAsync(); await tx.CommitAsync(); return Results.NoContent();
        });
    }
}
