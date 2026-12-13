using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Siyue;

public static class HandoutDrafts
{
    // Bounds apply to UTF-8 JSON bytes, not .NET character count.
    const int MaxPayloadBytes = 1024 * 1024;
    const int MaxBodyBytes = MaxPayloadBytes + 65536;
    const int MaxKeyLength = 200;

    public static void Map(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("HandoutDrafts:Enabled")) return;
        app.MapGet("/api/v1/handout-drafts", List);
        app.MapGet("/api/v1/handout-drafts/{key}", Get);
        app.MapPut("/api/v1/handout-drafts/{key}", Put);
    }

    static Guid Actor(Access access)
    {
        var actor = access.User;
        Guard.That(actor.Role is "teacher" or "admin", "需要教师账号", 403);
        return actor.Id;
    }

    static void CheckKey(string key) => Guard.That(key.Length is > 0 and <= MaxKeyLength &&
        !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl), "草稿标识无效");

    static async Task<NpgsqlConnection> Connection(Data db, CancellationToken ct)
    {
        Guard.That(db.Database.IsNpgsql(), "草稿需要 PostgreSQL", 503);
        await db.Database.OpenConnectionAsync(ct);
        return (NpgsqlConnection)db.Database.GetDbConnection();
    }

    static JsonElement? Payload(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        using var doc = JsonDocument.Parse(reader.GetString(ordinal));
        return doc.RootElement.Clone();
    }

    static async Task<IResult> Get(string key, Data db, Access access, CancellationToken ct)
    {
        var staff = Actor(access);
        CheckKey(key);
        var connection = await Connection(db, ct);
        await using var command = new NpgsqlCommand("""
            SELECT "Rev", "Payload"::text FROM public."HandoutDrafts"
            WHERE "StaffId" = @staff AND "Key" = @key
            """, connection);
        command.Parameters.AddWithValue("staff", NpgsqlDbType.Uuid, staff);
        command.Parameters.AddWithValue("key", NpgsqlDbType.Text, key);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.Ok(new { rev = 0L, payload = (JsonElement?)null });
        return Results.Ok(new { rev = reader.GetInt64(0), payload = Payload(reader, 1) });
    }

    static async Task<IResult> List(Data db, Access access, string? after, int? limit, CancellationToken ct)
    {
        var staff = Actor(access);
        if (after != null) CheckKey(after);
        Guard.That((limit ?? 10) is > 0 and <= 20, "每页最多 20 份草稿");
        var connection = await Connection(db, ct);
        await using var command = new NpgsqlCommand("""
            SELECT "Key", "Rev", "Payload"::text FROM public."HandoutDrafts"
            WHERE "StaffId" = @staff AND "Key" > @after ORDER BY "Key" LIMIT @limit
            """, connection);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Text, after ?? "");
        command.Parameters.AddWithValue("limit", NpgsqlDbType.Integer, limit ?? 10);
        command.Parameters.AddWithValue("staff", NpgsqlDbType.Uuid, staff);
        var rows = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new { key = reader.GetString(0), rev = reader.GetInt64(1), payload = Payload(reader, 2) });
        return Results.Ok(rows);
    }

    static async Task<IResult> Put(string key, HttpRequest request, Data db, Access access, CancellationToken ct)
    {
        var staff = Actor(access);
        CheckKey(key);
        if (request.ContentLength > MaxBodyBytes) return Results.StatusCode(413);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int count = await request.Body.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0) break;
            if (bytes.Length + count > MaxBodyBytes) return Results.StatusCode(413);
            bytes.Write(buffer, 0, count);
        }
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes.ToArray()); }
        catch (JsonException) { return Results.BadRequest(new { error = "无效的 JSON" }); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rev", out var revElement) ||
                revElement.ValueKind != JsonValueKind.Number || !revElement.TryGetInt64(out long rev) ||
                rev < 0 || rev == long.MaxValue || !root.TryGetProperty("payload", out var payload) ||
                payload.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                return Results.BadRequest(new { error = "需要有效 rev 和对象或 null 类型的 payload" });
            string? payloadJson = payload.ValueKind == JsonValueKind.Null ? null : payload.GetRawText();
            if (payloadJson != null && Encoding.UTF8.GetByteCount(payloadJson) > MaxPayloadBytes)
                return Results.StatusCode(413);

            var connection = await Connection(db, ct);
            // Two parameterized single statements make both creation and updates
            // atomic: the PK arbitrates concurrent creates, and the WHERE clause
            // arbitrates updates. Never recreate a row over a tombstone.
            string sql = rev == 0 ? """
                INSERT INTO public."HandoutDrafts" ("StaffId", "Key", "Rev", "Payload")
                VALUES (@staff, @key, 1, @payload)
                ON CONFLICT ("StaffId", "Key") DO NOTHING
                RETURNING "Rev", "Payload"::text
                """ : """
                UPDATE public."HandoutDrafts" SET "Rev" = "Rev" + 1, "Payload" = @payload
                WHERE "StaffId" = @staff AND "Key" = @key AND "Rev" = @rev AND "Payload" IS NOT NULL
                RETURNING "Rev", "Payload"::text
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("staff", NpgsqlDbType.Uuid, staff);
            command.Parameters.AddWithValue("key", NpgsqlDbType.Text, key);
            command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, (object?)payloadJson ?? DBNull.Value);
            if (rev != 0) command.Parameters.AddWithValue("rev", NpgsqlDbType.Bigint, rev);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.Conflict(new { error = "草稿版本冲突" });
            return Results.Ok(new { rev = reader.GetInt64(0), payload = Payload(reader, 1) });
        }
    }
}
