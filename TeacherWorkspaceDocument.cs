using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Siyue;

// Transition endpoint for the existing edu:workspace document, not a second copy.
// Never look up a teacher by name, and never accept an owner from the browser.
public static class TeacherWorkspaceDocument
{
    public sealed record Save(int Rev, JsonElement Payload);
    sealed record Owner(string Key, long? TeacherId);
    sealed record Document(int Rev, string Payload, DateTime UpdatedAt);
    const string Route = "/api/v1/workspace";

    public static void Map(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("WorkspaceDocument:Enabled")) return;
        app.MapGet(Route, Get);
        app.MapPut(Route, Put).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024 * 1024));
    }

    static async Task<Owner> Resolve(Data db, Access access, CancellationToken ct)
    {
        var actor = access.User;
        Guard.That(actor.Role is "teacher" or "admin", "需要教师账号", 403);
        Guard.That(db.Database.IsNpgsql(), "工作区需要统一 PostgreSQL 库", 503);
        var staff = actor.Id.ToString("D");
        var staffKey = "s:" + staff;
        var mapping = await db.Database.SqlQuery<long?>($"""
            SELECT teacher_id AS "Value" FROM core.identity WHERE staff_id={staff} FOR SHARE
            """).ToListAsync(ct);
        var teacher = mapping.SingleOrDefault();
        if (teacher is null) return new(staffKey, null);
        // A historical staff document must be reconciled, not silently abandoned after a mapping change.
        if (await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM core.document WHERE owner={staffKey}
                AND namespace='edu:workspace' AND key='workspace'
            """).AnyAsync(ct)) throw new ApiException(422, "发现待核对的旧工作区，已暂停同步，请联系管理员");
        return new($"t:{teacher.Value}", teacher);
    }

    static async Task<IResult> Get(Data db, Access access, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var owner = await Resolve(db, access, ct);
        var doc = await db.Database.SqlQuery<Document>($"""
            SELECT rev AS "Rev",payload::text AS "Payload",updated_at AS "UpdatedAt" FROM core.document
            WHERE owner={owner.Key} AND namespace='edu:workspace' AND key='workspace'
            """).SingleOrDefaultAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new {data = new {rev = doc?.Rev ?? 0, payload = doc == null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(doc.Payload), updated_at = doc?.UpdatedAt}});
    }

    static async Task<IResult> Put(Save body, Data db, Access access, CancellationToken ct)
    {
        Guard.That(body.Rev >= 0 && body.Payload.ValueKind == JsonValueKind.Object &&
            body.Payload.TryGetProperty("handouts", out var handouts) && handouts.ValueKind == JsonValueKind.Array, "工作区格式不正确");
        var payload = body.Payload.GetRawText();
        Guard.That(payload.Length <= 200000, "工作区超过上限，请拆分讲义", 422);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var owner = await Resolve(db, access, ct);
        // Refuse the new writer if the database has not fenced the former writer.
        // The write trigger independently enforces the role under table-level DDL locks.
        // A zero-row UPDATE obtains the normal writer lock without broadening the
        // app role's grants. The fence cannot disappear between this check and CAS.
        await db.Database.ExecuteSqlRawAsync("UPDATE core.document SET payload=payload WHERE false", ct);
        var fenced = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT FROM pg_trigger
                WHERE tgrelid='core.document'::regclass
                  AND tgname='siyue_single_workspace_writer' AND tgenabled IN ('O','A')
                  AND tgfoid=to_regprocedure('core.enforce_workspace_writer()')
                  AND tgargs=convert_to(current_user::text,'UTF8') || decode('00','hex')
            ) AS "Value"
            """).SingleAsync(ct);
        Guard.That(fenced, "统一工作区尚未完成写入切换，请联系管理员", 503);
        // Rev zero is create-only, never an unconditional update. One statement decides the winner.
        FormattableString sql;
        if (body.Rev == 0) sql = $"""
            INSERT INTO core.document(owner,teacher_id,namespace,key,payload)
            VALUES ({owner.Key},{owner.TeacherId},'edu:workspace','workspace',{payload}::jsonb)
            ON CONFLICT (owner,namespace,key) DO NOTHING RETURNING rev AS "Value"
            """;
        else sql = $"""
            UPDATE core.document SET payload={payload}::jsonb,rev=rev+1,updated_at=now()
            WHERE owner={owner.Key} AND namespace='edu:workspace' AND key='workspace' AND rev={body.Rev}
            RETURNING rev AS "Value"
            """;
        var saved = await db.Database.SqlQuery<int>(sql).ToListAsync(ct);
        if (saved.Count == 0) return Results.Conflict(new {error="工作区已更新，请重新核对"});
        await tx.CommitAsync(ct);
        return Results.Ok(new {data=new {rev=saved.Single()}});
    }
}
