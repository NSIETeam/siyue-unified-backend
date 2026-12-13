using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Siyue;

[McpServerToolType]
public sealed class WrongPrintMcpTools(Data db, Access access, Files files, IObjects objects)
{
    [McpServerTool(Name = "list_classes", ReadOnly = true, OpenWorld = false)]
    [Description("按班级名查询账号可用的班级，返回班级 ID 和课程 ID。")]
    public Task<object> Classes(CancellationToken ct, string? query = null, int page = 1, int pageSize = 50) =>
        Run(() => Automation.ListClasses(query, page, pageSize, db, access, ct));

    [McpServerTool(Name = "list_class_students", ReadOnly = true, OpenWorld = false)]
    [Description("读取班级学生名单。指定课程可同时核实该班级课程的权限。")]
    public Task<object> Students(Guid classId, CancellationToken ct, Guid? courseId = null) =>
        Run(async () => {
            await access.Class(classId, courseId);
            var students = await db.Students.AsNoTracking().Where(x => x.ClassId == classId)
                .OrderBy(x => x.Code).ThenBy(x => x.Id).Select(x => new { x.Id, x.Name }).ToArrayAsync(ct);
            return new { items = students };
        });

    [McpServerTool(Name = "list_class_wrong_history", ReadOnly = true, OpenWorld = false)]
    [Description("查看班级错题登记历史。可按课程和学生筛选，返回课程名、登记来源及课次 ID。")]
    public Task<object> ClassHistory(Guid classId, CancellationToken ct, Guid? courseId = null, Guid? studentId = null, int page = 1) =>
        Run(() => ClassWrongHistory.List(classId, courseId, studentId, page, db, access, ct));

    [McpServerTool(Name = "get_class_wrong_history_entry", ReadOnly = true, OpenWorld = false)]
    [Description("查看一条班级错题登记的学生和错题。kind、entryId 和 courseId 使用 list_class_wrong_history 返回值。")]
    public Task<object> ClassHistoryEntry(Guid classId, string kind, Guid entryId, Guid courseId, CancellationToken ct, Guid? studentId = null) =>
        Run(() => ClassWrongHistory.Detail(classId, kind, entryId, courseId, studentId, db, access, files, ct));

    [McpServerTool(Name = "list_student_wrong_history", ReadOnly = true, OpenWorld = false)]
    [Description("分页查询学生的历史错题。state 可选 wrong、correct、unfinished、all，日期带时区。返回可用于导出的题目 ID。")]
    public Task<object> WrongHistory(Guid studentId, Guid courseId, string? state = null, string? query = null,
        DateTimeOffset? from = null, DateTimeOffset? to = null, int page = 1, int pageSize = 20) =>
        Run(() => StudentHistory.List(studentId, courseId, from, to, null, state, query, page, pageSize, db, access));

    [McpServerTool(Name = "export_student_wrong_questions", Destructive = false, OpenWorld = false)]
    [Description("为一个学生生成历史错题打印文档，最多 500 道题。返回文档 ID，调用超时后先核对生成记录，避免重复导出。")]
    public Task<object> ExportHistory(Guid studentId, Guid courseId, Guid[] questionIds) =>
        Run(() => StudentHistory.Export(studentId, new(courseId, questionIds), db, access));

    [McpServerTool(Name = "export_session_wrong_questions", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("为指定课次中已登记错题的学生生成打印文档。layout 可选 analysis 或 compilation。以同一 requestKey 和参数重试。")]
    public Task<object> ExportSession(Guid sessionId, Guid[] studentIds, string requestKey, string layout = "analysis", Guid[]? questionIds = null) =>
        Run(() => ClassSessions.Export(sessionId, new(studentIds, layout, questionIds, requestKey), db, access));

    [McpServerTool(Name = "get_export", ReadOnly = true, OpenWorld = false)]
    [Description("查询已生成或正在生成的错题文档。ready 后可指定 includePdfLink 获取临时 PDF 下载链接。")]
    public Task<object> Export(Guid documentId, bool includePdfLink = false) =>
        Run(async () => {
            var doc = await access.Document(documentId);
            var download = includePdfLink && doc.State == "ready"
                ? await LearningEndpoints.DownloadExport(documentId, "pdf", access, files, db) : null;
            return new { doc.Id, doc.BatchId, doc.State, doc.Error, download };
        });

    [McpServerTool(Name = "list_printers", ReadOnly = true, OpenWorld = false)]
    [Description("查询工作台打印机、单双面支持和当前设备状态。提交打印时使用返回的打印机 ID。")]
    public Task<object> Printers() => Run(() => PrintingEndpoints.ListPrinters(db, access));

    [McpServerTool(Name = "submit_print", Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description("提交实体打印任务。先向用户列出文档、打印机、份数、单双面并取得明确确认，再传入 confirmed=true。重试须复用同一个 requestKey。")]
    public Task<object> Print(Guid[] documentIds, Guid printerId, int copies, bool duplex, string requestKey,
        bool confirmed, bool waitForDocuments = false) =>
        Run(async () => {
            Guard.That(confirmed, "请先确认文档、打印机、份数和单双面，再提交打印");
            var jobs = await PrintingEndpoints.Create(new(documentIds, printerId, copies, duplex, requestKey, waitForDocuments),
                null, db, access, objects);
            return new { jobs = jobs.Select(x => new { x.Id, x.BatchId, x.DocumentId, x.PrinterId, x.State, x.Copies, x.Duplex }) };
        });

    [McpServerTool(Name = "get_print_job", ReadOnly = true, OpenWorld = false)]
    [Description("查询单个打印任务。submitted 表示已提交给打印机，uncertain 需要现场核实。")]
    public Task<object> PrintJob(Guid jobId, CancellationToken ct) =>
        Run(async () => {
            var job = await db.PrintJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId, ct)
                ?? throw new ApiException(404, "打印任务不存在");
            await access.Document(job.DocumentId);
            return new { job.Id, job.DocumentId, job.PrinterId, job.State, job.Copies, job.Duplex, job.Detail, job.CreatedAt };
        });

    static async Task<object> Run(Func<Task<object>> work)
    {
        try { return await work(); }
        catch (ApiException e) { throw new McpException(e.Message); }
    }
}
