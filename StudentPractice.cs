using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Siyue;

public sealed class StudentPractice : Entity
{
    public Guid StudentId { get; set; }
    public Guid ClassId { get; set; }
    public Guid CourseId { get; set; }
    public int Number { get; set; }
    public int Revision { get; set; }
    public string Basis { get; set; } = "";
    public string ItemsJson { get; set; } = "[]";
    public Guid? DocumentId { get; set; }
    public string? ResultsJson { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
}

public sealed record PracticeSlot(BankSelection Question, string Text, string Topic, string Reason,
    string Detail, string Source, bool Locked = false, Guid? OriginalId = null);
public sealed record PracticeChange(int Revision, string Basis, int Index, BankSelection Question, string Search = "");
public sealed record PracticeIssue(int Revision, string Basis, Guid RequestId);
public sealed record PracticeReview(Dictionary<string, string> Results);

public sealed class StudentPracticeWorkspace(Data db, Access access, LibraryWorkspace library, MaterialQuestionBank bank,
    LibraryWorkspaceStore labels, IConfiguration configuration)
{
    sealed record Source(Guid? OriginalId, string Text, string Topic, string Fingerprint, string Result, DateTimeOffset At);
    sealed record Candidate(LibraryWorkspaceQuestion Value, string Topic, string Grade, string Fingerprint);
    sealed record Target(string Topic, string Reason, string Detail, string Text = "", Guid? OriginalId = null);
    sealed record Lesson(Guid Id, Guid HandoutId, string Date, string Title, bool Reviewed, int Revision, bool? Absent);
    sealed record Context(Student Student, Guid Course, string Subject, string Grade, StudentPractice[] Issued,
        StudentPractice? Saved, PracticeSlot[] Slots, Candidate[] Pool, HashSet<string> Excluded, string Basis, string Notice);

    // Direct curricular relationships. Topic hierarchy in the search catalog is not a prerequisite graph.
    static readonly (string Before, string After)[] MathEdges = [
        ("最小公倍数", "通分"), ("分数的基本性质", "通分"),
        ("通分", "异分母分数加减"), ("同分母分数加减", "异分母分数加减"),
        ("异分母分数加减", "分数加减混合运算"), ("异分母分数加减", "分数加减应用"),
        ("一元一次方程", "二元一次方程组"), ("二元一次方程组", "一次函数与方程组"),
        ("相似三角形", "锐角三角函数"), ("一元二次方程", "二次函数与方程")
    ];
    static readonly (string Name, string[] Aliases)[] Specific = [
        ("分数加减混合运算", ["分数加减混合", "分数加、减混合"]),
        ("分数加减应用", ["分数加减应用", "分数加减法应用", "分数加减法解决问题"]),
        ("分数与小数互化", ["分数与小数互化", "分数和小数互化", "化成最简分数", "化成小数"]),
        ("异分母分数加减", ["异分母分数加减", "异分母分数的加", "异分母分数的减", "异分母分数加法", "异分母分数减法"]),
        ("同分母分数加减", ["同分母分数加减", "同分母分数的加", "同分母分数的减"]),
        ("分数大小比较", ["分数大小比较", "比较分数的大小"]),
        ("一次函数与方程组", ["一次函数与方程组", "一次函数与二元一次方程"]),
        ("二次函数与方程", ["二次函数与方程", "二次函数与一元二次方程"]),
        ("最小公倍数", ["最小公倍数"]), ("分数的基本性质", ["分数的基本性质"]),
        ("通分", ["通分"])
    ];
    static readonly string[] Grades = ["一年级", "二年级", "三年级", "四年级", "五年级", "六年级",
        "初一", "初二", "初三", "高一", "高二", "高三"];
    static readonly string[] GradeAliases = ["七年级", "八年级", "九年级"];
    static readonly string[] Verdicts = ["correct", "wrong", "unfinished"];
    static readonly Regex Label = new(@"^\s*[【\[(（]?\s*(参考答案|答案与解析|答案|解析|解答|详解|试题分析|解)\s*[】\])）：:]", RegexOptions.Multiline);
    static readonly Regex Fractions = new(@"(?<!\d)\d+\s*[/／]\s*\d+");
    static readonly Regex Characters = new(@"[\p{IsCJKUnifiedIdeographs}a-zA-Z]+");
    static string Hash(object value) => LibraryWorkspaceStore.Hash(Json.Write(value));
    static string Grade(string text)
    {
        for (var i = 0; i < GradeAliases.Length; i++)
            if (text.Contains(GradeAliases[i])) return Grades[6 + i];
        return Grades.FirstOrDefault(text.Contains) ?? "";
    }

    static string Operation(string stem)
    {
        var text = stem.Normalize(NormalizationForm.FormKC).Replace('−', '-');
        if (text.Contains("通分")) return "通分";
        if (text.Contains("比较") || text.Contains("大小")) return "比较";
        if (text.Contains('+') && text.Contains('-')) return "混合";
        if (text.Contains('+')) return "加法";
        if (text.Contains('-')) return "减法";
        return "";
    }

    static string Topic(string subject, string text, IEnumerable<string> tags, string context = "")
    {
        if (subject == "数学") {
            var metadata = string.Join(" ", tags) + " " + context;
            var specific = Specific.FirstOrDefault(rule => rule.Aliases.Any(alias => metadata.Contains(alias)));
            if (specific.Name != null) return specific.Name;
            var matches = Fractions.Matches(text.Normalize(NormalizationForm.FormKC));
            if (matches.Count >= 2 && text.Length <= 150) {
                var operation = Operation(text);
                if (operation == "混合") return "分数加减混合运算";
                if (operation == "比较") return "分数大小比较";
                if (operation is "加法" or "减法") {
                    var denominators = matches.Select(m => m.Value.Split('/')[1].Trim()).Distinct().Count();
                    return denominators == 1 ? "同分母分数加减" : "异分母分数加减";
                }
            }
            specific = Specific.FirstOrDefault(rule => rule.Aliases.Any(alias => text.Contains(alias)));
            if (specific.Name != null) return specific.Name;
        }
        return LibraryClassification.Knowledge(subject, text, tags)
            .Where(name => name is not ("期末与综合复习" or "应用题") && name.Length <= 80)
            .OrderByDescending(name => name.Length).FirstOrDefault() ?? "";
    }

    static string Fingerprint(string subject, string text) => LocalQuestionBank.Fingerprint(subject, text);
    static PracticeSlot[] Items(StudentPractice version) => Json.Read<PracticeSlot[]>(version.ItemsJson);
    static string Today() => Clock.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    static string Heading(Student child, int number)
    {
        var title = child.Name + " · 个人练习 第" + number + "版";
        return title.Length <= 80 ? title : child.Name[..Math.Min(45, child.Name.Length)] + " · 个人练习 第" + number + "版";
    }

    async Task<Context> Load(Guid id, Guid course, CancellationToken ct)
    {
        var child = await StudentHistory.StudentScope(id, course, db, access);
        var name = await db.Courses.Where(c => c.Id == course).Select(c => c.Name).SingleOrDefaultAsync(ct)
            ?? throw new ApiException(404, "课程不存在");
        var className = await db.Classes.Where(c => c.Id == child.ClassId).Select(c => c.Name).SingleAsync(ct);
        var subject = LocalQuestionBank.Subjects.FirstOrDefault(s => name.Contains(s, StringComparison.Ordinal)) ?? "";
        var grade = Grade(name);
        if (grade.Length == 0) grade = Grade(className);
        var versions = await Scoped(child, course).AsNoTracking().OrderByDescending(x => x.Number).ToArrayAsync(ct);
        var issued = versions.Where(v => v.Number > 0).ToArray();
        var saved = versions.SingleOrDefault(v => v.Number == 0);
        var history = await StudentHistory.Items(child, course, db, access);
        var lessons = await (from m in db.ClassSessionMarks.AsNoTracking()
            join s in db.ClassSessions.AsNoTracking() on m.ClassSessionId equals s.Id
            join h in db.Handouts.AsNoTracking() on s.HandoutId equals h.Id
            join l in db.Lectures.AsNoTracking() on h.LectureId equals l.Id
            where s.ClassId == child.ClassId && s.CourseId == course && m.StudentId == child.Id
            select new Lesson(s.Id, h.Id, s.LessonDate, l.Title, m.Reviewed, m.Revision,
                db.Attendances.Where(a => a.StudentId == child.Id && a.LectureId == h.LectureId)
                    .Select(a => (bool?)a.Absent).FirstOrDefault())).ToArrayAsync(ct);
        lessons = lessons.Where(l => (l.Reviewed || l.Absent == false) && l.Absent != true &&
            DateOnly.TryParseExact(l.Date, "yyyy-MM-dd", out _) && string.CompareOrdinal(l.Date, Today()) <= 0)
            .OrderByDescending(l => l.Date).ThenBy(l => l.Id).ToArray();
        var configuredEdges = configuration.GetSection("StudentPractice:Prerequisites:" + subject).Get<string[][]>() ?? [];
        var edges = (subject == "数学" ? MathEdges : []).Concat(configuredEdges
            .Where(edge => edge is { Length: 2 } && edge[0] is { Length: > 0 and <= 80 } &&
                edge[1] is { Length: > 0 and <= 80 } && edge[0] != edge[1])
            .Select(edge => (Before: edge[0], After: edge[1]))).Distinct().ToArray();
        var taught = new List<(Lesson Lesson, string Topic)>();
        foreach (var handout in lessons.GroupBy(lesson => lesson.HandoutId)) {
            var metadata = await labels.Labels("h:" + handout.Key, ct);
            foreach (var lesson in handout) {
                var points = metadata.Revision > 0 ? metadata.KnowledgePoints.Where(name => name is { Length: > 0 and <= 80 }).ToArray() : [];
                if (points.Length == 0) {
                    var inferred = Topic(subject, lesson.Title, [], lesson.Title);
                    if (inferred.Length > 0) points = [inferred];
                }
                taught.AddRange(points.Select(point => (lesson, point)));
            }
        }
        var recent = taught.OrderByDescending(x => x.Lesson.Date).ThenBy(x => x.Lesson.Id).FirstOrDefault().Topic;
        var learned = taught.Select(x => x.Topic).ToHashSet();
        var basis = Hash(new {
            subject, grade, edges = edges.Select(e => new { e.Before, e.After }),
            taught = taught.Select(x => new { x.Lesson.Id, x.Topic }),
            history = history.Select(h => new { h.QuestionId, h.Text, Events = h.Events.Select(e => new { e.Id, e.State, e.RecordedAt }) }),
            lessons,
            retests = issued.Where(v => v.ReviewedAt.HasValue).Select(v => new { v.Id, v.ReviewedAt, v.ResultsJson })
        });
        if (subject.Length == 0 || grade.Length == 0)
            return new(child, course, subject, grade, issued, saved, [], [], [], basis, "请完善课程学科和班级年级后组题。");

        // A previously issued version is immutable. The same unchanged evidence cannot issue another copy.
        if (issued.FirstOrDefault()?.Basis == basis && saved == null)
            return new(child, course, subject, grade, issued, saved, [], [], [], basis, "本次练习已生成，请查看已出卷版本或登记复测。");

        var gradeIndex = Array.IndexOf(Grades, grade);
        var pool = (await library.Questions(ct)).Select(q => new {
            Entry = q,
            Grade = Grade(string.Join(" ", q.Tags.GetValueOrDefault("grade") ?? [q.Question.Grade])),
            Subject = (q.Tags.GetValueOrDefault("subject") ?? [q.Question.Subject]).FirstOrDefault()
        }).Where(q => q.Subject == subject && Array.IndexOf(Grades, q.Grade) is var rank &&
            rank >= 0 && rank <= gradeIndex && q.Entry.Question.Text.Trim().Length >= 4 && !Label.IsMatch(q.Entry.Question.Text))
            .Select(q => new Candidate(q.Entry, Topic(subject, q.Entry.Question.Text, q.Entry.KnowledgePoints, q.Entry.Question.Lecture),
                q.Grade, Fingerprint(subject, q.Entry.Question.Text))).Where(q => q.Topic.Length > 0).ToArray();

        var evidence = new List<Source>();
        foreach (var h in history) {
            var topic = Topic(subject, h.Text, [], h.Title);
            if (topic.Length == 0) continue;
            var key = Fingerprint(subject, h.Text);
            var marks = h.Events.Where(e => e.Kind != "retest").OrderBy(e => e.RecordedAt).ThenBy(e => e.Id).ToArray();
            if (marks.LastOrDefault()?.State == "unmarked") continue;
            var start = marks.LastOrDefault(e => e.State == "unmarked")?.RecordedAt ?? DateTimeOffset.MinValue;
            evidence.AddRange(h.Events.Where(e => e.RecordedAt > start && e.State is "correct" or "wrong")
                .Select(e => new Source(h.QuestionId, h.Text, topic, key, e.State, e.RecordedAt)));
        }
        foreach (var version in issued.Where(v => v.ReviewedAt.HasValue && v.ResultsJson != null)) {
            var results = Json.Read<Dictionary<string,string>>(version.ResultsJson!);
            evidence.AddRange(Items(version).Where(x => results.GetValueOrDefault(x.Question.Id) is "wrong" or "correct")
                .Select(x => new Source(null, x.Text, x.Topic, Fingerprint(subject, x.Text),
                    results[x.Question.Id], version.ReviewedAt!.Value)));
        }

        var groups = evidence.GroupBy(x => x.Topic).ToDictionary(g => g.Key, g => g.ToArray());
        bool Stable(string topic)
        {
            if (!groups.TryGetValue(topic, out var observations)) return false;
            var lastWrong = observations.Where(x => x.Result == "wrong").Select(x => x.At).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            return observations.Where(x => x.Result == "correct" && x.At > lastWrong)
                .Select(x => x.Fingerprint).Distinct().Take(2).Count() == 2;
        }
        var risks = evidence.Where(e => e.Result == "wrong" && !Stable(e.Topic)).GroupBy(e => e.Topic)
            .Select(g => (Topic: g.Key, Count: g.Count(), Latest: g.OrderByDescending(x => x.At).First()))
            .OrderByDescending(g => g.Count).ThenByDescending(g => g.Latest.At).ThenBy(g => g.Topic, StringComparer.Ordinal).ToArray();
        var upstream = (from risk in risks where risk.Count >= 2
            from edge in edges where edge.After == risk.Topic && edge.Before != recent && !Stable(edge.Before) &&
                (learned.Contains(edge.Before) || groups.ContainsKey(edge.Before))
            select (Edge: edge, Risk: risk)).FirstOrDefault();
        var downstream = edges.Where(e => Stable(e.Before) && learned.Contains(e.After) && e.After != recent)
            .Select(e => e.After).Distinct().FirstOrDefault();
        var targets = risks.Where(g => g.Topic != recent && g.Topic != upstream.Edge.Before && g.Topic != downstream).Take(3)
            .Select(g => new Target(g.Topic, "历史变式", $"这个考点有 {g.Count} 次已确认错题", g.Latest.Text, g.Latest.OriginalId)).ToList();
        if (upstream.Edge.Before != null)
            targets.Add(new(upstream.Edge.Before, "前置检查", $"用一道基础题检查「{upstream.Edge.After}」的先修步骤"));
        if (recent != null) {
            var alsoWrong = risks.FirstOrDefault(r => r.Topic == recent);
            targets.Add(new(recent, "新课巩固", alsoWrong.Count > 0 ? "近期已学，这个考点也有已确认错题" : "来自近期实际到课的课次",
                alsoWrong.Latest?.Text ?? "", alsoWrong.Latest?.OriginalId));
        }
        if (downstream != null) targets.Add(new(downstream, "下游应用", "先修考点已有复测证据，后续内容已学过"));

        var excluded = history.Select(h => Fingerprint(subject, h.Text))
            .Concat(evidence.Select(e => e.Fingerprint))
            .Concat(issued.SelectMany(Items).Select(x => Fingerprint(subject, x.Text))).ToHashSet();
        var live = pool.ToDictionary(c => c.Value.Question.Id);
        var preserved = saved == null ? [] : Items(saved).Where(x => x.Locked &&
            live.TryGetValue(x.Question.Id, out var q) && q.Value.Question.Revision == x.Question.Revision &&
            !excluded.Contains(q.Fingerprint)).ToArray();
        PracticeSlot[] slots;
        if (saved?.Basis == basis && Items(saved).All(x => live.TryGetValue(x.Question.Id, out var q) &&
            q.Value.Question.Revision == x.Question.Revision && !excluded.Contains(q.Fingerprint))) {
            slots = Items(saved);
        } else {
            slots = Compose(pool, targets, preserved, excluded, grade);
        }
        var missing = targets.Select(t => t.Topic).Except(slots.Select(x => x.Topic)).ToArray();
        var notice = missing.Length > 0 ? "题库中暂无适合的未练新题：" + string.Join("、", missing) :
            slots.Length == 0 ? "本课程暂无可用的批改、复测或已学知识点记录。" : "";
        if (saved != null && Items(saved).Count(x => x.Locked) > preserved.Length)
            notice = "有已锁定题目因题库更新或权限变化需要重新选择。" + notice;
        return new(child, course, subject, grade, issued, saved, slots, pool, excluded, basis, notice);
    }

    static PracticeSlot[] Compose(Candidate[] candidates, List<Target> targets, PracticeSlot[] pinned,
        HashSet<string> excluded, string grade)
    {
        var rows = pinned.ToList();
        var used = new HashSet<string>(excluded);
        foreach (var slot in pinned) used.Add(candidates.First(c => c.Value.Question.Id == slot.Question.Id).Fingerprint);
        foreach (var target in targets) {
            if (rows.Count >= 6) break;
            if (rows.Any(x => x.Topic == target.Topic)) continue;
            var match = Rank(candidates.Where(c => c.Topic == target.Topic && !used.Contains(c.Fingerprint)),
                target.Text, grade).FirstOrDefault();
            if (match == null) continue;
            used.Add(match.Fingerprint);
            rows.Add(Slot(match, target));
        }
        return rows.ToArray();
    }

    static PracticeSlot Slot(Candidate candidate, Target target, bool locked = false)
    {
        var q = candidate.Value.Question;
        return new(new(q.Id, q.Revision), q.Text, candidate.Topic, target.Reason, target.Detail, q.SourceTitle, locked, target.OriginalId);
    }

    static HashSet<string> Tokens(string text) => Characters.Matches(text).SelectMany(m =>
        Enumerable.Range(0, Math.Max(0, m.Length - 1)).Select(i => m.Value.Substring(i, 2))).ToHashSet();
    static IEnumerable<Candidate> Rank(IEnumerable<Candidate> candidates, string text, string grade)
    {
        var tokens = Tokens(text);
        var method = Operation(text);
        return candidates.OrderByDescending(x => method.Length > 0 && Operation(x.Value.Question.Text) == method)
            .ThenByDescending(x => x.Grade == grade)
            .ThenByDescending(x => Tokens(x.Value.Question.Text).Count(tokens.Contains))
            .ThenBy(x => x.Value.Question.Id, StringComparer.Ordinal);
    }

    IQueryable<StudentPractice> Scoped(Student child, Guid course) => db.StudentPractices.Where(p =>
        p.ClassId == child.ClassId && p.CourseId == course && p.StudentId == child.Id);

    static string DraftToken(Context c) => Hash(new { c.Basis, c.Slots });

    static void Current(Context c, int revision, string basis)
    {
        Guard.That((c.Saved?.Revision ?? 0) == revision && DraftToken(c) == basis, "批改、题库或换题记录已变化，请刷新练习", 409);
    }

    static Candidate[] Candidates(Context c, int index, string search)
    {
        Guard.That(index >= 0 && index < c.Slots.Length && search.Length <= 80, "换题位置或搜索词无效");
        var slot = c.Slots[index];
        var used = c.Slots.Select(x => Fingerprint(c.Subject, x.Text)).Concat(c.Excluded).ToHashSet();
        var method = Operation(slot.Text);
        var pick = Rank(c.Pool.Where(q => !used.Contains(q.Fingerprint) && (search.Length == 0
            ? q.Topic == slot.Topic && (method.Length == 0 || Operation(q.Value.Question.Text) == method)
            : q.Topic.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                q.Value.KnowledgePoints.Any(tag => tag.Contains(search, StringComparison.OrdinalIgnoreCase)))), slot.Text, c.Grade);
        return pick.DistinctBy(x => x.Fingerprint).Take(12).ToArray();
    }

    public async Task<object> View(Guid id, Guid course, CancellationToken ct)
    {
        var c = await Load(id, course, ct);
        return new { studentName = c.Student.Name, c.Subject, c.Grade, c.Notice, basis = DraftToken(c),
            revision = c.Saved?.Revision ?? 0, items = c.Slots,
            versions = c.Issued.Select(v => new { v.Number, v.DocumentId, v.ReviewedAt }) };
    }

    public async Task<object> Options(Guid id, Guid course, int index, int revision, string basis, string? q, CancellationToken ct)
    {
        var c = await Load(id, course, ct);
        Current(c, revision, basis);
        return Candidates(c, index, (q ?? "").Trim()).Select(x => new { question = x.Value.Question, x.Topic }).ToArray();
    }

    public async Task Replace(Guid id, Guid course, PracticeChange input, CancellationToken ct)
    {
        Guard.That(input.Question != null && input.Search is { Length: <= 80 }, "候选题参数无效");
        try {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await SaveReplacement(id, course, input, ct);
            await tx.CommitAsync(ct);
        } catch (Exception e) when (Concurrent(e)) {
            throw new ApiException(409, "练习已被其他请求更新，请刷新后重试");
        }
    }

    async Task SaveReplacement(Guid id, Guid course, PracticeChange input, CancellationToken ct)
    {
        var c = await Load(id, course, ct);
        Current(c, input.Revision, input.Basis);
        var picked = Candidates(c, input.Index, input.Search.Trim()).FirstOrDefault(x =>
            x.Value.Question.Id == input.Question.Id && x.Value.Question.Revision == input.Question.Revision);
        Guard.That(picked != null, "候选已变化，请重新选题", 409);
        var original = c.Slots[input.Index];
        var target = picked!.Topic == original.Topic
            ? new Target(original.Topic, original.Reason, original.Detail, OriginalId: original.OriginalId)
            : new Target(picked.Topic, "老师选题", $"复测按「{picked.Topic}」归档");
        c.Slots[input.Index] = Slot(picked, target, true);
        var row = await Scoped(c.Student, course).SingleOrDefaultAsync(x => x.Number == 0, ct);
        Guard.That((row?.Revision ?? 0) == input.Revision, "老师的选题已变化，请刷新", 409);
        if (row == null) {
            row = new() { StudentId = id, ClassId = c.Student.ClassId, CourseId = course };
            db.StudentPractices.Add(row);
        }
        row.Revision++;
        row.Basis = c.Basis;
        row.ItemsJson = Json.Write(c.Slots);
        await Save(ct);
    }

    static bool Concurrent(Exception e) => e is DbUpdateConcurrencyException ||
        e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 or 5 } ||
        e is Npgsql.PostgresException { SqlState: "23505" or "40001" or "40P01" } ||
        e is DbUpdateException { InnerException: { } cause } && Concurrent(cause);
    async Task Save(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (Exception e) when (Concurrent(e)) { throw new ApiException(409, "练习状态已变化，请刷新后重试"); }
    }

    public async Task<object> Issue(Guid id, Guid course, PracticeIssue input, CancellationToken ct)
    {
        Guard.That(input.RequestId != Guid.Empty, "请求标识无效");
        try {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var child = await StudentHistory.StudentScope(id, course, db, access);
            var old = await Scoped(child, course).AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.RequestId && x.Number > 0, ct);
            if (old != null) return new { old.Number, old.DocumentId };
            var c = await Load(id, course, ct);
            Current(c, input.Revision, input.Basis);
            Guard.That(c.Slots.Length > 0, "暂无可出卷题目", 409);
            var number = (c.Issued.FirstOrDefault()?.Number ?? 0) + 1;
            var document = await bank.CreateForStudent(new(Heading(child, number), $"个人练习 第{number}版", Today(),
                c.Slots.Select(x => x.Question).ToArray(), input.RequestId), child, course, ct);
            var saved = await Scoped(child, course).SingleOrDefaultAsync(x => x.Number == 0, ct);
            if (saved != null) db.StudentPractices.Remove(saved);
            var version = new StudentPractice { Id = input.RequestId, StudentId = id, ClassId = child.ClassId, CourseId = course,
                Number = number, Revision = 1, Basis = c.Basis, ItemsJson = Json.Write(c.Slots), DocumentId = document.Id };
            db.StudentPractices.Add(version);
            await Save(ct);
            await tx.CommitAsync(ct);
            return new { version.Number, version.DocumentId };
        } catch (Exception e) when (Concurrent(e)) {
            throw new ApiException(409, "练习已被其他请求更新，请刷新后重试");
        }
    }

    public async Task<object> Version(Guid id, Guid course, int number, CancellationToken ct)
    {
        var child = await StudentHistory.StudentScope(id, course, db, access);
        var version = await Scoped(child, course).AsNoTracking().SingleOrDefaultAsync(x => x.Number == number && x.Number > 0, ct)
            ?? throw new ApiException(404, "练习版本不存在");
        return new { version.Number, version.DocumentId, version.ReviewedAt, items = Items(version),
            results = version.ResultsJson == null ? null : Json.Read<Dictionary<string,string>>(version.ResultsJson) };
    }

    public async Task Review(Guid id, Guid course, int number, PracticeReview input, CancellationToken ct)
    {
        var child = await StudentHistory.StudentScope(id, course, db, access);
        var version = await Scoped(child, course).SingleOrDefaultAsync(x => x.Number == number && x.Number > 0, ct)
            ?? throw new ApiException(404, "练习版本不存在");
        var items = Items(version);
        Guard.That(input.Results != null && items.Length == input.Results.Count &&
            items.All(x => input.Results.TryGetValue(x.Question.Id, out var state) && Verdicts.Contains(state)), "请逐题登记复测结果");
        var json = Json.Write(items.ToDictionary(x => x.Question.Id, x => input.Results![x.Question.Id]));
        if (version.ResultsJson == json) return;
        Guard.That(version.ReviewedAt == null, "这个版本已经确认复测", 409);
        version.Revision++;
        version.ResultsJson = json;
        version.ReviewedAt = Clock.Now;
        await Save(ct);
    }

    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/students/{id:guid}/practice")
            .AddEndpointFilter(async (context, next) => {
                context.HttpContext.Response.Headers.CacheControl = "private, no-store";
                return await next(context);
            });
        routes.MapGet("", (Guid id, Guid courseId, StudentPracticeWorkspace work, CancellationToken ct) => work.View(id, courseId, ct));
        routes.MapGet("/candidates", (Guid id, Guid courseId, int index, int revision, string basis, string? q,
            StudentPracticeWorkspace work, CancellationToken ct) => work.Options(id, courseId, index, revision, basis, q, ct));
        routes.MapPut("/selection", async (Guid id, Guid courseId, PracticeChange input, StudentPracticeWorkspace work, CancellationToken ct) => {
            await work.Replace(id, courseId, input, ct);
            return Results.NoContent();
        });
        routes.MapPost("/versions", (Guid id, Guid courseId, PracticeIssue input, StudentPracticeWorkspace work, CancellationToken ct) => work.Issue(id, courseId, input, ct));
        routes.MapGet("/versions/{number:int}", (Guid id, Guid courseId, int number, StudentPracticeWorkspace work, CancellationToken ct) => work.Version(id, courseId, number, ct));
        routes.MapPut("/versions/{number:int}/retest", async (Guid id, Guid courseId, int number, PracticeReview input,
            StudentPracticeWorkspace work, CancellationToken ct) => {
            await work.Review(id, courseId, number, input, ct);
            return Results.NoContent();
        });
    }
}
