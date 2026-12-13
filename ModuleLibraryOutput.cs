using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

public sealed record ModulePick(string BookId, string ModuleId, BankSelection[] Originals, BankSelection[] Questions, BankSelection[]? NoteOriginals=null);
public sealed record ModuleComposition(string Title, string Purpose, string HandoutTemplate, string QuestionTemplate,
    ModulePick[] Modules, Guid RequestId);
public sealed record ModulePaperNote(int BeforeQuestionIndex, MaterialPaperQuestion Content);
public sealed record ModulePaperSection(string Book, string Lecture, string Title, string Difficulty, ModulePaperNote[] Notes, int QuestionCount);
public sealed record ModulePaperLayout(ResearchTemplate Template, string QuestionTemplate, string Purpose, ModulePaperSection[] Sections);

public sealed partial class MaterialQuestionBank
{
    // Resolve a whole teacher selection against a single access-scoped review index.
    internal async Task<Dictionary<string, MaterialPaperQuestion>> ModuleSelections(IReadOnlyList<(BankSelection Pick, string Subject)> selections, bool freeze, CancellationToken ct)
    {
        var result = new Dictionary<string, MaterialPaperQuestion>();
        if (selections.Count == 0) return result;
        var available = (await Index(ct)).ToDictionary(x => x.View.Id);
        foreach (var (selection, subject) in selections.Distinct()) {
            Guard.That(available.TryGetValue(selection.Id, out var item) && item.View.Revision == selection.Revision,
                "所选题目已更新或不再可见，请重新选题", 409);
            Guard.That(subject.Length == 0 || subject == item!.View.Subject, "换入的题目不属于本讲义学科，请重新选题", 409);
            if (freeze && !result.ContainsKey(selection.Id)) result[selection.Id] = await Payload(item!, ct);
        }
        return result;
    }
}

public static class ModuleLibraryOutput
{
    const string Version = "module-library-v1";
    static readonly string[] Purposes = ["auto", "预习", "巩固", "拔高", "复习", "中考复习"];

    static Guid Owner(Access access) {
        Guard.That(access.User.Role is "teacher" or "admin", "需要教师账号", 403);
        return access.User.Id;
    }

    public static void Map(WebApplication app) {
        var api = app.MapGroup("/api/module-library").AddEndpointFilter(async (ctx, next) => {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(ctx);
        });
        api.MapGet("/templates", (Access a, ResearchStore store, CancellationToken ct) => store.Templates(Owner(a), ct));
        api.MapPost("/outline", async (ModuleComposition input, Access access, ModuleLibrary library, ResearchStore templates,
            MaterialQuestionBank bank, CancellationToken ct) => {
            var (layout, _) = await Resolve(input, Owner(access), library, templates, bank, false, ct);
            return new { title = input.Title.Trim(), layout.Purpose, modules = layout.Sections.Select(s => new { s.Book, s.Title, s.Lecture, s.Difficulty, s.QuestionCount }),
                questionCount = layout.Sections.Sum(s => s.QuestionCount) };
        });
        api.MapPost("/documents", Create);
        api.MapGet("/documents/{id:guid}", async (Guid id, Access access, Files files, CancellationToken ct) => {
            var owner = Owner(access);
            var d = await access.Document(id);
            Guard.That(d.Kind == "question-paper" && d.TemplateVersion == Version, "讲义不存在", 404);
            string? pdfUrl = null, docxUrl = null;
            if (d.State == "ready") {
                pdfUrl = await files.Grant(d.PdfKey, "application/pdf", ExportFileNames.Safe(d.StudentName, "pdf"), owner);
                docxUrl = await files.Grant(d.DocxKey, WordDocuments.DocxType, ExportFileNames.Safe(d.StudentName, "docx"), owner);
            }
            return new { d.Id, title = d.StudentName, d.State, d.Error, pdfUrl, docxUrl };
        });
    }

    static bool ValidQuestion(BankSelection q) => q?.Id is { Length: >0 and <=240 } && q.Revision is { Length: >0 and <=160 };

    static async Task<(ModulePaperLayout Layout, MaterialPaperQuestion[] Questions)> Resolve(ModuleComposition input, Guid owner,
        ModuleLibrary library, ResearchStore templates, MaterialQuestionBank bank, bool freeze, CancellationToken ct)
    {
        Guard.Name(input.Title ?? "");
        Guard.That(Purposes.Contains(input.Purpose) && input.QuestionTemplate is "example" or "exercise" or "source", "请选择有效的用途和题目模板");
        var templateId = input.HandoutTemplate == "handout" ? "standard" : input.HandoutTemplate;
        var template = (await templates.Templates(owner, ct)).SingleOrDefault(t => t.Id == templateId)
            ?? throw new ApiException(400, "讲义模板不存在，请重新选择");
        ResearchTemplates.Validate(template);
        Guard.That(input.Modules is { Length: >0 and <=100 } &&
            input.Modules.All(m => m != null && m.BookId is { Length: >0 and <=240 } && m.ModuleId is { Length: >0 and <=240 } &&
                m.Originals is { Length: <=500 } && m.Questions != null && m.Originals.Length == m.Questions.Length &&
                m.Questions.All(ValidQuestion) && m.Originals.All(ValidQuestion) &&
                (m.NoteOriginals == null || m.NoteOriginals.All(ValidQuestion))), "模块或题位信息无效");
        Guard.That(input.Modules.Select(m => (m.BookId, m.ModuleId)).Distinct().Count() == input.Modules.Length, "已重复添加模块");
        var selected = input.Modules.SelectMany(m => m.Questions).ToArray();
        Guard.That(selected.Length <= 500, "单份讲义最多可包含500题，请分册生成");
        var books = new Dictionary<string, ModuleLibraryDetail>();
        var sections = new List<ModulePaperSection>();
        var bankPicks = new List<(BankSelection, string)>();
        foreach (var pick in input.Modules) {
            if (!books.TryGetValue(pick.BookId, out var book)) {
                book = await library.Open(pick.BookId, ct);
                books.Add(pick.BookId, book);
            }
            var row = book.Lectures.SelectMany(l => l.Modules.Select(m => (Lecture: l, Module: m)))
                .SingleOrDefault(row => row.Module.Id == pick.ModuleId);
            Guard.That(row.Module != null, "模块已变更，请重新打开来源讲义", 409);
            var module = row.Module!;
            var current = module.Questions.Select(q => new BankSelection(q.Id, q.Revision));
            Guard.That(current.SequenceEqual(pick.Originals), "模块原题已变更，请重新添加该模块", 409);
            if (pick.NoteOriginals != null)
                Guard.That(module.NoteRows.Select(n => new BankSelection(n.Id, n.Revision)).SequenceEqual(pick.NoteOriginals),
                    "模块讲解已变更，请重新添加该模块", 409);
            var occupied = pick.Originals.Select(q => q.Id).ToHashSet();
            for (var i = 0; i < pick.Questions.Length; i++) {
                var q = pick.Questions[i];
                if (q.Id != pick.Originals[i].Id)
                    Guard.That(occupied.Add(q.Id), "同一模块内请使用不同的换入题目", 409);
                if (!q.Id.StartsWith("prep-", StringComparison.Ordinal))
                    bankPicks.Add((q, q.Id == pick.Originals[i].Id ? "" : book.Book.Subject));
                Guard.That(!q.Id.StartsWith("prep-", StringComparison.Ordinal) || q == pick.Originals[i],
                    "所选原题已不属于该模块，请重新选题", 409);
            }
            Guard.That(!freeze || module.Questions.Length + module.NoteRows.Length > 0, "模块还没有可供生成的正文，请选择已有内容的模块", 422);
            var notes = new List<ModulePaperNote>();
            if (freeze)
                foreach (var note in module.NoteRows)
                    notes.Add(new(note.BeforeQuestionIndex,
                        await library.FreezeOriginal(pick.BookId, pick.ModuleId, note.Id, note.Revision, ct)));
            sections.Add(new(book.Book.Title, row.Lecture!.Title, module.Title, module.Difficulty, notes.ToArray(), pick.Questions.Length));
        }
        var purpose = input.Purpose == "auto" ? DefaultPurpose(sections) : input.Purpose;
        var layout = new ModulePaperLayout(template, input.QuestionTemplate, purpose, sections.ToArray());
        var sources = await bank.ModuleSelections(bankPicks, freeze, ct);
        if (!freeze) return (layout, []);
        var questions = new List<MaterialPaperQuestion>(selected.Length);
        foreach (var pick in input.Modules)
            foreach (var q in pick.Questions)
                questions.Add(sources.TryGetValue(q.Id, out var payload) ? payload :
                    await library.FreezeOriginal(pick.BookId, pick.ModuleId, q.Id, q.Revision, ct));
        await bank.ModuleSelections(bankPicks, false, ct);
        return (layout, questions.ToArray());
    }

    public static string DefaultPurpose(IEnumerable<ModulePaperSection> modules) {
        var sources = string.Join(' ', modules.Select(m => m.Book + " " + m.Lecture + " " + m.Title));
        if (sources.Contains("中考")) return "中考复习";
        if (sources.Contains("复习")) return "复习";
        var levels = modules.Select(m => m.Difficulty).Where(d => d is "基础" or "中等" or "进阶").Distinct().ToArray();
        return levels.Length > 1 ? "复习" : levels.FirstOrDefault() switch { "基础" => "预习", "进阶" => "拔高", _ => "巩固" };
    }

    static async Task<MaterialPaperResult> Create(ModuleComposition input, Access access, ModuleLibrary library, ResearchStore templates,
        MaterialQuestionBank bank, Data db, CancellationToken ct)
    {
        var owner = Owner(access);
        Guard.That(input.RequestId != Guid.Empty, "生成请求缺少编号");
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"module-library/{owner}/{input.RequestId}"))[..16]);
        var hash = LibraryObjects.Sha(Encoding.UTF8.GetBytes(Json.Write(input)));
        MaterialPaperResult Existing(ExportDocument d) {
            Guard.That(d.StaffId == owner && d.TemplateVersion == Version &&
                Json.Read<MaterialPaperSnapshot>(d.SnapshotJson).RequestHash == hash, "请求已用于另一份讲义", 409);
            return new(d.Id, d.State);
        }
        var existing = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        if (existing != null) return Existing(existing);
        Guard.That(await db.Documents.CountAsync(d => d.StaffId == owner && d.Kind == "question-paper" &&
            (d.State == "queued" || d.State == "processing"), ct) < 3, "请等待正在生成的讲义完成", 429);
        var (layout, questions) = await Resolve(input, owner, library, templates, bank, true, ct);
        var title = input.Title.Trim();
        var snapshot = Json.Write(new MaterialPaperSnapshot(title, "", "", hash, questions, ModuleLayout: layout));
        Guard.That(Encoding.UTF8.GetByteCount(snapshot) <= 16 * 1024 * 1024, "讲义内容较大，请分册生成", 422);
        var doc = new ExportDocument { Id = id, BatchId = id, StaffId = owner, Kind = "question-paper", Layout = "module-handout",
            StudentName = title, TemplateVersion = Version, SourceFileName = ExportFileNames.Safe(title, "docx"), SnapshotJson = snapshot };
        db.AddRange(doc, new WorkItem { Id = id, Kind = "question-paper", EntityId = id },
            new Audit { StaffId = owner, Action = "module-library.generate", TargetId = id });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) {
            db.ChangeTracker.Clear();
            var saved = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
            if (saved == null) throw;
            return Existing(saved);
        }
        return new(id, doc.State);
    }
}
