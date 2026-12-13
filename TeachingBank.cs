using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Text.Json;

namespace Siyue;

public static partial class TeachingBank
{
    sealed record CatalogRow(string Id, string Subject, string Stage, string Grade, string Difficulty,
        string QType, string Kind, string Stem, string Options, string Answer, string Analysis,
        string Source, string Tags, string Teaching, bool Reviewed, string? PointId);
    public sealed record SharedQuestion(string Id, string Stem, int Difficulty,
        string? Grade = null, string? Module = null, string? Type = null,
        string[]? KnowledgePoints = null, string? Answer = null, string? Analysis = null, string[]? Options = null);
    public sealed record RecommendationInput(string? Subject = null, string? Stage = null, string? Topic = null,
        string? Type = null, int? Limit = null, string[]? ExcludeIds = null, string? PointId = null);

    static void Teacher(Access access) => Guard.That(access.User.Role is "admin" or "teacher", "需要教师账号", 403);

    internal static readonly Dictionary<string, string> Subjects = new(StringComparer.Ordinal) {
        ["math"] = "数学", ["physics"] = "物理", ["chemistry"] = "化学", ["biology"] = "生物",
        ["english"] = "英语", ["chinese"] = "语文", ["geography"] = "地理", ["history"] = "历史",
        ["morality"] = "道德与法治", ["science"] = "科学", ["unknown"] = "未标注"
    };
    static readonly string[] Grades = ["一年级", "二年级", "三年级", "四年级", "五年级", "六年级",
        "七年级", "八年级", "九年级", "高一", "高二", "高三"];

    static async Task<(CatalogRow[] Items, long Total)> Search(Data db, string? text, string? subject,
        string? stage, string? grade, string? module, string? chapter, string? type, string? difficulty,
        string? source, string? tagged, int page, int size, string[] exclude, bool lessonOnly, bool recommendation,
        CancellationToken ct, string? pointId = null, bool diagnosticOnly = false)
    {
        Guard.That(page > 0 && size is > 0 and <= 100, "分页参数无效");
        Guard.That((text?.Length ?? 0) <= 180 && exclude.Length <= 1000, "搜索内容过长");
        if (!string.IsNullOrEmpty(subject))
            subject = Subjects.FirstOrDefault(x => x.Value == subject).Key ?? subject;
        string[] middleSchool = ["初一", "初二", "初三"];
        var gradeNumber = Array.IndexOf(Grades, grade);
        var middleNumber = Array.IndexOf(middleSchool, grade);
        if (middleNumber >= 0) gradeNumber = middleNumber + 6;
        var equivalentGrades = gradeNumber < 0 ? new[] { grade ?? "" } :
            [Grades[gradeNumber], (gradeNumber + 1).ToString(),
                gradeNumber is >= 6 and <= 8 ? middleSchool[gradeNumber - 6] : Grades[gradeNumber]];
        var qtype = type switch { "选择题" or "单选题" => "choice", "填空题" or "numeric" or "fill" => "blank",
            "解答题" or "简答题" => "solution", _ => type ?? "" };

        var query = (text ?? "").Trim();
        var pattern = "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var predicates = new List<string>();
        var parameters = new List<NpgsqlParameter>();
        void Where(string key, string? value, string predicate) {
            if (string.IsNullOrEmpty(value)) return;
            predicates.Add(predicate);
            parameters.Add(new(key, value));
        }
        Where("q", query, """
            (b.key = @q OR b.stem ILIKE @pattern OR t.name ILIKE @pattern
             OR b.meta->'teaching'->>'knowledgePoints' ILIKE @pattern
             OR b.meta->'teaching'->>'source' ILIKE @pattern
             OR b.meta->'teaching'->>'lecture' ILIKE @pattern)
            """);
        if (query.Length > 0) parameters.Add(new("pattern", pattern));
        Where("subject", subject, "b.subject = @subject");
        const string stageSql = "COALESCE(NULLIF(b.stage, ''), b.meta->'diagnostic'->>'stage', '')";
        Where("stage", stage, stageSql + " = @stage");
        Where("module", module, "b.meta ? 'teaching' AND b.meta #>> '{{teaching,module}}' = @module");
        Where("chapter", chapter, "b.meta->'teaching'->>'chapter' = @chapter");
        Where("type", qtype, "b.qtype = @type");
        Where("difficulty", difficulty, "(b.difficulty = @difficulty OR b.meta->'teaching'->>'difficulty' = @difficulty)");
        Where("source", source, "b.source_key = @source");
        Where("point", pointId, "b.topic_key = @point");
        if (!string.IsNullOrEmpty(grade)) {
            predicates.Add("(b.grade = ANY(@grades) OR b.meta->'teaching'->>'grade' = ANY(@grades))");
            parameters.Add(new("grades", equivalentGrades));
        }
        if (tagged == "done") predicates.Add("b.topic_key IS NOT NULL");
        if (tagged == "todo") predicates.Add("b.topic_key IS NULL");
        if (exclude.Length > 0) {
            predicates.Add("NOT (b.key = ANY(@exclude))");
            parameters.Add(new("exclude", exclude));
        }
        if (lessonOnly) predicates.Add("b.meta ? 'teaching' AND b.meta->'teaching'->>'owner' = 'public'");
        if (recommendation)
            predicates.Add("b.answer <> '' AND b.solution <> '' AND b.source_key <> 'teaching-shared' AND b.topic_key IS NOT NULL");
        if (diagnosticOnly)
            predicates.Add("b.source_key = 'cnm-diag' AND b.meta ? 'diagnostic' AND b.verify <> ''");
        var where = predicates.Count > 0 ? "WHERE " + string.Join(" AND ", predicates) : "";
        const string catalogFrom = "FROM bank.question b LEFT JOIN bank.topic t ON t.key = b.topic_key";
        object[] Params() => parameters.Select(p => (object)((ICloneable)p).Clone()).ToArray();
        var count = recommendation ? 0 : await db.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" " + catalogFrom + " " + where, Params()).SingleAsync(ct);
        var exactFirst = query.Length > 0 ? "CASE WHEN b.key = @q THEN 0 ELSE 1 END, " : "";
        var ordering = "ORDER BY " + exactFirst + (recommendation ? "CASE WHEN t.name = @q THEN 0 ELSE 1 END, b.key" :
            "CASE WHEN b.source_key IN ('teaching-seed','teaching-template','teaching-handout','teaching-shared','tal-scq5k') THEN 0 ELSE 1 END, b.key");
        parameters.Add(new("size", size));
        parameters.Add(new("offset", checked((long)(page - 1) * size)));
        var querySql = """
            SELECT b.key AS "Id", b.subject AS "Subject", STAGE_EXPRESSION AS "Stage", b.grade AS "Grade",
                   b.difficulty AS "Difficulty", CASE WHEN b.source_key = 'tal-scq5k' AND jsonb_array_length(b.options) = 0
                        THEN 'solution' ELSE b.qtype END AS "QType", b.kind AS "Kind", b.stem AS "Stem",
                   COALESCE(b.meta->'diagnostic'->'options', b.meta->'teaching'->'options', b.options)::text AS "Options",
                   b.answer AS "Answer", b.solution AS "Analysis",
                   COALESCE(b.source_key, '') AS "Source",
                   COALESCE(b.meta->'teaching'->'knowledgePoints', jsonb_build_array(t.name))::text AS "Tags",
                   COALESCE(b.meta->'teaching', jsonb_build_object())::text AS "Teaching",
                   (b.verify <> '' AND b.source_key = 'cnm-diag' AND b.meta ? 'diagnostic') AS "Reviewed",
                   b.topic_key AS "PointId"
            """.Replace("STAGE_EXPRESSION", stageSql, StringComparison.Ordinal)
                + " " + catalogFrom + " " + where + " " + ordering + " LIMIT @size OFFSET @offset";
        var rows = await db.Database.SqlQueryRaw<CatalogRow>(querySql, Params()).ToArrayAsync(ct);
        return (rows, count);
    }

    static Dictionary<string, object?> Question(CatalogRow row)
    {
        var question = JsonSerializer.Deserialize<Dictionary<string, object?>>(row.Teaching)!;
        var options = JsonSerializer.Deserialize<string[]>(row.Options) ?? [];
        var tags = (JsonSerializer.Deserialize<string?[]>(row.Tags) ?? []).OfType<string>().ToArray();
        var subject = Subjects.GetValueOrDefault(row.Subject, row.Subject);
        var labels = options.Select((option, i) => $"{(char)('A' + i)}．{option}").ToArray();
        question["id"] = row.Id;
        question["stem"] = row.Stem;
        question["opts"] = labels;
        question["options"] = options;
        question["stemFull"] = labels.Length == 0 ? row.Stem : row.Stem + "\n" + string.Join("\n", labels);
        question["answer"] = row.Answer;
        question["analysis"] = row.Analysis;
        question["subject"] = subject;
        question["stage"] = row.Stage;
        question["knowledgePoints"] = tags;
        question["tags"] = tags;
        question["owner"] = "public";
        question["tagged"] = tags.Length > 0;
        question["sourceKey"] = row.Source;
        question.TryAdd("grade", int.TryParse(row.Grade, out var number) && number is >= 1 and <= 12 ? Grades[number - 1] : row.Grade);
        question.TryAdd("difficulty", int.TryParse(row.Difficulty, out var difficulty) ? Math.Clamp(difficulty, 1, 5) :
            row.Difficulty is "easy" or "基础" ? 2 : row.Difficulty is "hard" or "困难" ? 4 : 3);
        question.TryAdd("type", row.QType switch { "choice" => "选择题", "blank" or "fill" or "numeric" => "填空题", _ => "解答题" });
        question.TryAdd("src", "shared");
        question.TryAdd("source", row.Source == "cnm-diag" ? "知识点练习" : "教研室公共题库");
        question["reviewed"] = row.Reviewed;
        question["pointId"] = row.PointId;
        if (question.ContainsKey("img")) question["images"] = new[] { question["img"] };
        return question;
    }

    static async Task<object> Publish(SharedQuestion input, Access access, Data db, CancellationToken ct)
    {
        Teacher(access);
        Guard.That(Guid.TryParse(input.Id, out var id), "共享标识无效");
        var stem = input.Stem?.Trim() ?? "";
        var module = input.Module?.Trim() ?? "";
        var grade = input.Grade?.Trim() ?? "";
        var type = input.Type?.Trim() ?? "";
        var answer = input.Answer?.Trim() ?? "";
        var analysis = input.Analysis?.Trim() ?? "";
        var options = (input.Options ?? []).Select(option => option?.Trim() ?? "").ToArray();
        var tags = (input.KnowledgePoints ?? []).Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim()).Distinct().ToArray();
        Guard.That(stem.Length is > 0 and <= 12000 && answer.Length <= 2000 && analysis.Length <= 12000 &&
            grade.Length <= 12 && module.Length <= 48 && tags.Length <= 12 && tags.All(t => t.Length <= 80) &&
            options.Length <= 8 && options.All(option => option.Length is > 0 and <= 4000) &&
            input.Difficulty is >= 1 and <= 5 && type is "选择题" or "填空题" or "解答题", "共享题内容或标签无效");
        var key = "share-" + id.ToString("N");
        var actor = access.User.Id.ToString("D");
        var stage = grade.StartsWith('高') ? "高中" : grade.StartsWith('初') || grade is "七年级" or "八年级" or "九年级" ? "初中" :
            Grades.Take(6).Contains(grade) ? "小学" : "";
        var qtype = type == "选择题" ? "choice" : type == "填空题" ? "blank" : "solution";
        var meta = JsonSerializer.Serialize(new { publishedBy = actor, teaching = new { id = key, stem, grade, module,
            type, stage, difficulty = input.Difficulty, knowledgePoints = tags, options,
            source = "教师共享", src = "shared", owner = "public" } });
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT COALESCE(bank.publish_teaching_question({key}, {actor}, {stem}, {grade}, {stage}, {qtype},
                {input.Difficulty.ToString()}, {answer}, {analysis}, {meta}), '') AS "Value"
            """).ToArrayAsync(ct);
        Guard.That(rows.SingleOrDefault() == key, "共享标识已被使用", 409);
        return new { id = key };
    }

    internal static async Task<object> Recommend(RecommendationInput input, Data db, Access access, CancellationToken ct)
    {
        Teacher(access);
        Guard.That(!string.IsNullOrWhiteSpace(input.Topic), "请选择知识点");
        Guard.That((input.PointId?.Length ?? 0) <= 120, "知识点无效");
        var excluded = (input.ExcludeIds ?? []).Select(id => id.StartsWith("platform:", StringComparison.Ordinal)
            ? id["platform:".Length..] : id).ToArray();
        var result = await Search(db, input.Topic, input.Subject, input.Stage, null, null, null, input.Type,
            null, null, null, 1, Math.Clamp(input.Limit ?? 5, 1, 30), excluded, false, true, ct,
            input.PointId, diagnosticOnly: !string.IsNullOrEmpty(input.PointId));
        return new { status = "ok", matches = result.Items.Select(row => new { question = Question(row) }) };
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/teaching-bank", async (Data db, Access access, string? q, string? subject,
            string? stage, string? grade, string? module, string? chapter, string? type, string? difficulty,
            string? source, string? tagged, int? page, int? size, bool? lesson, CancellationToken ct) => {
            Teacher(access);
            var result = await Search(db, q, subject, stage, grade, module, chapter, type, difficulty, source,
                tagged, page ?? 1, size ?? 20, [], lesson ?? false, false, ct);
            var unfiltered = new[] { q, subject, stage, grade, module, chapter, type, difficulty, source, tagged }
                .All(string.IsNullOrEmpty) && lesson != true;
            var catalogTotal = unfiltered ? result.Total :
                await db.Database.SqlQueryRaw<long>("SELECT count(key) AS \"Value\" FROM bank.question").SingleAsync(ct);
            return new { items = result.Items.Select(Question), total = result.Total, catalogTotal };
        });
        app.MapGet("/api/teaching-bank/materials", (string? q, string? subject, string? grade, string? tag,
            string? source, string? scope, int? page, MaterialQuestionBank bank, CancellationToken ct) =>
            bank.List(q, subject, grade, tag, source, scope, page ?? 1, ct));
        app.MapGet("/api/teaching-bank/materials/question", (string id, MaterialQuestionBank bank, CancellationToken ct) =>
            bank.Detail(id, ct));
        app.MapPost("/api/teaching-bank/share", Publish);
        app.MapPost("/api/teaching-bank/recommendations", Recommend);
    }
}
