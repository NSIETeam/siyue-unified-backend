using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

public static class ClassWrongHistory
{
    sealed record Entry(Guid Id, string Kind, Guid CourseId, string Title, DateTimeOffset At);
    sealed record Mark(Guid StudentId, string Name, Guid[] Wrong, Dictionary<Guid,string> Notes);
    sealed class Legacy
    {
        public Guid HandoutId { get; init; }
        public Guid CourseId { get; init; }
        public string Title { get; init; } = "";
        public Guid StudentId { get; init; }
        public string Name { get; init; } = "";
        public Guid QuestionId { get; init; }
        public DateTimeOffset At { get; init; }
    }

    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api").AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(context);
        });
        routes.MapGet("/class-wrong-history/classes", Classes);
        routes.MapGet("/classes/{classId:guid}/wrong-history", List);
        routes.MapGet("/classes/{classId:guid}/wrong-history/{kind}/{id:guid}", Detail);
    }

    static async Task<object> Classes(Data db, Access access, CancellationToken ct)
    {
        var actor = access.User;
        var classes = actor.Role == "admin" ? db.Classes.IgnoreQueryFilters() : db.Classes.AsQueryable();
        var campuses = actor.Role == "admin" ? db.Campuses.IgnoreQueryFilters() : db.Campuses.AsQueryable();
        return await (from cl in classes.AsNoTracking()
            join campus in campuses.AsNoTracking() on cl.CampusId equals campus.Id
            where actor.Role == "admin" || db.Assignments.Any(a => a.ClassId == cl.Id && a.StaffId == actor.Id)
            orderby cl.Archived, campus.Name, cl.Name, cl.Id
            select new { cl.Id, cl.Name, cl.Archived, campus = campus.Name }).ToArrayAsync(ct);
    }

    static async Task RequireClass(Guid classId, Guid? courseId, Data db, Access access, CancellationToken ct)
    {
        if (access.User.Role == "admin") {
            Guard.That(await db.Classes.IgnoreQueryFilters().AnyAsync(cl => cl.Id == classId, ct), "班级不存在", 404);
            return;
        }
        await access.Class(classId, courseId);
    }

    static IQueryable<ClassSession> Sessions(Data db, Guid classId, Guid[] courses) =>
        from session in db.ClassSessions.AsNoTracking()
        join handout in db.Handouts on session.HandoutId equals handout.Id
        join lecture in db.Lectures.IgnoreQueryFilters() on handout.LectureId equals lecture.Id
        where session.ClassId == classId && courses.Contains(session.CourseId) && lecture.CourseId == session.CourseId &&
            (lecture.ClassId == null || lecture.ClassId == classId)
        select session;

    static IQueryable<Legacy> LegacyMarks(Data db, Guid classId, Guid[] courses, Guid? studentId) =>
        from wrong in db.WrongQuestions.AsNoTracking()
        join learner in db.Students.AsNoTracking() on wrong.StudentId equals learner.Id
        join question in db.Questions.AsNoTracking() on wrong.QuestionId equals question.Id
        join handout in db.Handouts.AsNoTracking() on question.HandoutId equals handout.Id
        join lecture in db.Lectures.IgnoreQueryFilters().AsNoTracking() on handout.LectureId equals lecture.Id
        where learner.ClassId == classId && courses.Contains(lecture.CourseId)
            && (lecture.ClassId == null || lecture.ClassId == classId)
            && (!studentId.HasValue || learner.Id == studentId)
            && !(from session in db.ClassSessions
                 join mark in db.ClassSessionMarks on session.Id equals mark.ClassSessionId
                 where session.ClassId == classId && session.CourseId == lecture.CourseId && session.HandoutId == handout.Id &&
                     mark.StudentId == learner.Id && mark.Reviewed
                 select mark.Id).Any()
        select new Legacy { HandoutId = handout.Id, CourseId = lecture.CourseId, Title = lecture.Title,
            StudentId = learner.Id, Name = learner.Name, QuestionId = question.Id, At = wrong.RecordedAt };

    static IQueryable<StudentPractice> Practices(Data db, Guid classId, Guid[] courses, Guid? studentId) =>
        db.StudentPractices.AsNoTracking().Where(p => p.ClassId == classId && p.Number > 0 && courses.Contains(p.CourseId) &&
            (!studentId.HasValue || p.StudentId == studentId) && p.ReviewedAt.HasValue && p.ResultsJson != null &&
            p.ResultsJson.Contains("\"wrong\"") && db.Students.Any(s => s.Id == p.StudentId && s.ClassId == classId));

    static DateTimeOffset SessionDate(string date, DateTimeOffset fallback) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)) : fallback;

    internal static async Task<object> List(Guid classId, Guid? courseId, Guid? studentId, int? page, Data db, Access access, CancellationToken ct)
    {
        await RequireClass(classId, courseId, db, access, ct);
        var pageNumber = page ?? 1;
        Guard.That(pageNumber is > 0 and <= 1000000, "页码无效");
        var actor = access.User;
        var assignments = db.Assignments.Where(a => a.ClassId == classId && (actor.Role == "admin" || a.StaffId == actor.Id))
            .Select(a => a.CourseId);
        var linked = actor.Role == "admin"
            ? assignments.Union(db.ClassSessions.Where(s => s.ClassId == classId).Select(s => s.CourseId))
                .Union(db.Lectures.IgnoreQueryFilters().Where(l => l.ClassId == classId).Select(l => l.CourseId))
                .Union(db.StudentPractices.Where(p => p.ClassId == classId).Select(p => p.CourseId))
                .Union(from w in db.WrongQuestions join s in db.Students on w.StudentId equals s.Id
                    join q in db.Questions on w.QuestionId equals q.Id join h in db.Handouts on q.HandoutId equals h.Id
                    join l in db.Lectures.IgnoreQueryFilters() on h.LectureId equals l.Id
                    where s.ClassId == classId && (l.ClassId == null || l.ClassId == classId)
                    select l.CourseId)
            : assignments;
        var courses = await db.Courses.IgnoreQueryFilters().AsNoTracking().Where(c => linked.Contains(c.Id))
            .OrderBy(c => c.Name).ThenBy(c => c.Id).Select(c => new { c.Id, c.Name }).ToArrayAsync(ct);
        var students = await db.Students.AsNoTracking().Where(s => s.ClassId == classId)
            .OrderBy(s => s.Name).ThenBy(s => s.Id).Select(s => new { s.Id, s.Name }).ToArrayAsync(ct);
        if (courseId.HasValue) Guard.That(courses.Any(c => c.Id == courseId), "课程不属于该班级", 404);
        if (studentId.HasValue) Guard.That(students.Any(s => s.Id == studentId), "学生不属于该班级", 404);
        var ids = courses.Where(c => !courseId.HasValue || courseId == c.Id).Select(c => c.Id).ToArray();

        var sessions = await (from session in Sessions(db, classId, ids)
            join handout in db.Handouts on session.HandoutId equals handout.Id
            join lecture in db.Lectures.IgnoreQueryFilters() on handout.LectureId equals lecture.Id
            where (from mark in db.ClassSessionMarks
                join student in db.Students on mark.StudentId equals student.Id
                where mark.ClassSessionId == session.Id && mark.Reviewed && mark.WrongIdsJson != "[]" &&
                    student.ClassId == classId && (!studentId.HasValue || student.Id == studentId)
                select mark.Id).Any()
            select new { session.Id, session.CourseId, session.LessonDate, session.CreatedAt, lecture.Title }).ToArrayAsync(ct);
        var legacy = await LegacyMarks(db, classId, ids, studentId)
            .GroupBy(x => new { x.HandoutId, x.CourseId, x.Title })
            .Select(g => new { g.Key.HandoutId, g.Key.CourseId, g.Key.Title, At = g.Max(x => x.At) }).ToArrayAsync(ct);
        var practice = await (from p in Practices(db, classId, ids, studentId) join s in db.Students on p.StudentId equals s.Id
            select new { p.Id, p.CourseId, p.ReviewedAt, p.Number, s.Name }).ToArrayAsync(ct);
        var entries = sessions.Select(s => new Entry(s.Id, "classroom", s.CourseId, s.Title, SessionDate(s.LessonDate, s.CreatedAt)))
            .Concat(legacy.Select(l => new Entry(l.HandoutId, "handout", l.CourseId, l.Title, l.At)))
            .Concat(practice.Select(p => new Entry(p.Id, "practice", p.CourseId, p.Name + " · 个人练习第" + p.Number + "版", p.ReviewedAt!.Value)))
            .OrderByDescending(x => x.At).ThenBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Id).ToArray();
        const int pageSize = 20;
        return new { courses, students, total = entries.Length, page = pageNumber, pageSize,
            entries = entries.Skip((pageNumber - 1) * pageSize).Take(pageSize) };
    }

    internal static async Task<object> Detail(Guid classId, string kind, Guid id, Guid courseId, Guid? studentId,
        Data db, Access access, Files files, CancellationToken ct)
    {
        await RequireClass(classId, courseId, db, access, ct);
        if (studentId.HasValue) {
            Guard.That(await db.Students.AnyAsync(s => s.Id == studentId && s.ClassId == classId, ct), "学生不属于该班级", 404);
        }
        if (kind == "practice") return await PracticeDetail(classId, id, courseId, studentId, db, ct);
        Guard.That(kind is "classroom" or "handout", "错题记录不存在", 404);
        Guid handoutId;
        Mark[] marks;
        if (kind == "classroom") {
            handoutId = await Sessions(db, classId, [courseId]).Where(s => s.Id == id).Select(s => (Guid?)s.HandoutId)
                .SingleOrDefaultAsync(ct) ?? throw new ApiException(404, "课次不存在");
            var rows = await (from mark in db.ClassSessionMarks.AsNoTracking()
                join s in db.Students on mark.StudentId equals s.Id
                where mark.ClassSessionId == id && mark.Reviewed && s.ClassId == classId && (!studentId.HasValue || s.Id == studentId)
                orderby s.Name, s.Id
                select new { s.Id, s.Name, mark.WrongIdsJson, mark.NotesJson }).ToArrayAsync(ct);
            marks = rows.Select(x => new Mark(x.Id, x.Name, Json.Read<Guid[]>(x.WrongIdsJson),
                Json.Read<Dictionary<Guid,string>>(x.NotesJson))).ToArray();
        } else {
            handoutId = id;
            var rows = await LegacyMarks(db, classId, [courseId], studentId).Where(x => x.HandoutId == id).ToArrayAsync(ct);
            Guard.That(rows.Length > 0, "讲义错题记录不存在", 404);
            marks = rows.GroupBy(x => new { x.StudentId, x.Name }).OrderBy(g => g.Key.Name).ThenBy(g => g.Key.StudentId)
                .Select(g => new Mark(g.Key.StudentId, g.Key.Name, g.Select(x => x.QuestionId).Distinct().ToArray(), [])).ToArray();
        }

        var ids = marks.SelectMany(x => x.Wrong).Distinct().ToArray();
        var rowsWithContent = await db.Questions.AsNoTracking().Where(q => q.HandoutId == handoutId && ids.Contains(q.Id))
            .OrderBy(q => q.Order).ThenBy(q => q.Id).ToArrayAsync(ct);
        var questions = new List<object>();
        foreach (var q in rowsWithContent) {
            var text = string.Join("\n", Json.Read<ContentBlock[]>(q.BlocksJson).Select(b => b.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
            var previews = new List<string>();
            foreach (var key in Json.Read<string[]>(q.PreviewsJson).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
                previews.Add(await files.Grant(key, "image/png", "错题预览.png", access.User.Id,
                    classId: classId, courseId: courseId));
            questions.Add(new { id = q.Id.ToString(), q.Label, text, previews });
        }
        var available = rowsWithContent.Select(q => q.Id).ToHashSet();
        return new { documentId = (Guid?)null, number = (int?)null, questions,
            students = marks.Select(m => new { m.StudentId, m.Name,
                wrong = rowsWithContent.Where(q => m.Wrong.Contains(q.Id)).Select(q => new { questionId = q.Id.ToString(), note = m.Notes.GetValueOrDefault(q.Id) }),
                missing = m.Wrong.Distinct().Count(q => !available.Contains(q)) }) };
    }

    static async Task<object> PracticeDetail(Guid classId, Guid id, Guid courseId, Guid? studentId, Data db, CancellationToken ct)
    {
        var row = await (from p in Practices(db, classId, [courseId], studentId)
            join student in db.Students on p.StudentId equals student.Id where p.Id == id
            select new { p.StudentId, student.Name, p.Number, p.DocumentId, p.ItemsJson, p.ResultsJson }).SingleOrDefaultAsync(ct)
            ?? throw new ApiException(404, "复测错题记录不存在");
        var wrong = Json.Read<Dictionary<string,string>>(row.ResultsJson!);
        var items = Json.Read<PracticeSlot[]>(row.ItemsJson).Select((item, index) => (item, index))
            .Where(x => wrong.GetValueOrDefault(x.item.Question.Id) == "wrong").ToArray();
        return new { row.DocumentId, row.Number,
            questions = items.Select(x => new { x.item.Question.Id, label = "第" + (x.index + 1) + "题", x.item.Text, previews = Array.Empty<string>() }),
            students = new[] { new { row.StudentId, row.Name,
                wrong = items.Select(x => new { questionId = x.item.Question.Id, note = x.item.Topic }),
                missing = wrong.Count(x => x.Value == "wrong") - items.Length } } };
    }
}
