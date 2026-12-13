using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
namespace Siyue;

public record StandardCourseInput(int Year, string Term, string Grade, string Subject, string Type, string RequestId);
public static class TeacherCourseCreation
{
    public static readonly string[] Terms = ["春季", "暑假", "秋季", "寒假", "全年"];
    public static readonly string[] Grades = ["一年级", "二年级", "三年级", "四年级", "五年级", "六年级", "初一", "初二", "初三", "高一", "高二", "高三", "跨年级"];
    public static readonly string[] Subjects = ["语文", "数学", "英语", "物理", "化学", "生物", "历史", "地理", "道德与法治", "政治", "科学", "综合"];
    public static readonly string[] Types = ["同步", "培优", "A+", "自招", "推荐生", "综评", "竞赛", "专题", "复习", "衔接", "综合能力", "刷题"];
    static Guid Id(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value))[..16]);
    static string Part(string? value, string[] choices, string label)
    {
        var part = (value ?? "").Trim().Normalize(NormalizationForm.FormKC);
        Guard.That(choices.Contains(part, StringComparer.Ordinal), $"请选择有效的{label}"); return part;
    }
    public static string Name(StandardCourseInput input)
    {
        Guard.That(input.Year is >= 2000 and <= 2100, "课程年份应为 2000–2100");
        return string.Join("·", input.Year.ToString(CultureInfo.InvariantCulture), Part(input.Term, Terms, "学期"), Part(input.Grade, Grades, "年级"), Part(input.Subject, Subjects, "学科"), Part(input.Type, Types, "课程类型"));
    }
    public static StandardCourseInput ParseName(string? raw, string requestId)
    {
        var name = (raw ?? "").Trim().Normalize(NormalizationForm.FormKC); var parts = name.Split('·');
        Guard.That(parts.Length == 5 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out _), "课程请按“年份·学期·年级·学科·类型”命名，例如 2026·秋季·初三·数学·推荐生");
        var input = new StandardCourseInput(int.Parse(parts[0], CultureInfo.InvariantCulture), parts[1], parts[2], parts[3], parts[4], requestId);
        Guard.That(Name(input) == name, "课程名称格式不规范，请使用创建课程表单"); return input;
    }
    public static Task<bool> Owns(Data db, Guid staffId, Guid courseId, CancellationToken ct = default) => db.Audits.AnyAsync(x => x.StaffId == staffId && x.TargetId == courseId && x.Action == "courses.create", ct);
    public static void MapTeacherCourseCreation(this WebApplication app)
    {
        app.MapGet("/api/course-naming-options", (Access access) => {
            Guard.That(access.User.Role is "admin" or "teacher", "需要教师或管理员身份", 403);
            return new { minimumYear = 2000, maximumYear = 2100, terms = Terms, grades = Grades, subjects = Subjects, types = Types, format = "年份·学期·年级·学科·类型" };
        });
        app.MapPost("/api/courses", async (StandardCourseInput input, Access access, Data db, CancellationToken ct) => Results.Ok(await Create(input, access, db, ct)));
    }
    public static async Task<Course> Create(StandardCourseInput input, Access access, Data db, CancellationToken ct = default)
    {
        var actor = access.User; Guard.That(actor.Role is "admin" or "teacher", "需要教师或管理员身份", 403);
        var name = Name(input); var request = input.RequestId?.Trim() ?? "";
        Guard.That(request.Length is > 0 and <= 120, "请重新打开创建课程表单");
        var auditId = Id($"course-request:{actor.Id}:{request}");
        async Task<Course?> Replay()
        {
            var audit = await db.Audits.AsNoTracking().SingleOrDefaultAsync(x => x.Id == auditId, ct);
            if (audit == null) return null;
            var saved = await db.Courses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == audit.TargetId, ct);
            Guard.That(audit.StaffId == actor.Id && audit.Action is "courses.create" or "courses.reuse" && saved?.Name == name && !saved.Retired, "本次请求已用于其他课程或课程已变更，请刷新后重试", 409);
            return saved;
        }
        var replay = await Replay(); if (replay != null) return replay;
        for (var attempt = 0; ; attempt++)
        {
            var course = await db.Courses.AsNoTracking().Where(x => x.Name == name && !x.Retired).OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
            var created = course == null;
            if (created)
            {
                var id = Id("course-standard:" + name);
                Guard.That(!await db.Courses.IgnoreQueryFilters().AnyAsync(x => x.Id == id || x.Name == name, ct), "同名课程已停用或归档，请联系管理员处理", 409);
                course = new Course { Id = id, Name = name }; db.Courses.Add(course);
            }
            db.Audits.Add(new Audit { Id = auditId, StaffId = actor.Id, Action = created ? "courses.create" : "courses.reuse", TargetId = course!.Id });
            try { await db.SaveChangesAsync(ct); return course; }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Course and audit are saved atomically; a concurrent matching request may have won.
                db.ChangeTracker.Clear(); replay = await Replay(); if (replay != null) return replay;
                if (!await db.Courses.AnyAsync(x => x.Name == name && !x.Retired, ct)) throw;
            }
        }
    }
}
