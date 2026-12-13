using System.Text.Json.Nodes;

namespace Siyue;

// 教师讲义草稿：按账号存一份 JSON，带 revision 乐观并发。
// 前端 module-draft.mjs 约定：
//   GET  /api/module-library/draft            -> {revision, changeId, draft}
//   PUT  /api/module-library/draft            -> {revision, changeId}
//   POST /api/module-library/draft/restore    -> []
public static class ModuleDraft
{
    sealed record Snapshot(int Revision, string? ChangeId, JsonNode? Draft);

    static string FileFor(IConfiguration config, Guid staff)
    {
        var storage = config["Storage:Directory"] ?? Path.Combine(AppContext.BaseDirectory, "storage");
        var root = Path.GetFullPath(Path.Combine(storage, "..", "drafts"));
        Directory.CreateDirectory(root);
        return Path.Combine(root, staff.ToString("N") + ".json");
    }

    static Snapshot Read(string file)
    {
        if (!File.Exists(file)) return new Snapshot(0, null, null);
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
            var revision = node?["revision"] is JsonValue v && v.TryGetValue<int>(out var r) ? r : 0;
            var changeId = node?["changeId"] is JsonValue c && c.TryGetValue<string>(out var s) ? s : null;
            var draft = node?["draft"] is JsonObject or JsonArray ? node["draft"]!.DeepClone() : null;
            return new Snapshot(revision, changeId, draft);
        }
        catch
        {
            return new Snapshot(0, null, null);
        }
    }

    static void Write(string file, Snapshot snapshot)
    {
        var node = new JsonObject
        {
            ["revision"] = snapshot.Revision,
            ["changeId"] = snapshot.ChangeId,
            ["updatedAt"] = Clock.Now.ToString("O"),
            ["draft"] = snapshot.Draft?.DeepClone(),
        };
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, node.ToJsonString());
        File.Move(temp, file, overwrite: true);
    }

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/module-library").AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
            return await next(ctx);
        });

        group.MapGet("/draft", (Access access, IConfiguration config) =>
        {
            var snapshot = Read(FileFor(config, access.User.Id));
            return Results.Ok(new { revision = snapshot.Revision, changeId = snapshot.ChangeId, draft = snapshot.Draft });
        });

        group.MapPut("/draft", (DraftInput input, Access access, IConfiguration config) =>
        {
            var file = FileFor(config, access.User.Id);
            var current = Read(file);
            Guard.That(input.Revision == current.Revision,
                "草稿已在其他页面更新", 409);
            var next = new Snapshot(current.Revision + 1, input.ChangeId ?? Guid.NewGuid().ToString(), input.Draft);
            Write(file, next);
            return Results.Ok(new { revision = next.Revision, changeId = next.ChangeId });
        });

        // 浏览器恢复副本由前端自己保存在 localStorage，服务端没有额外副本可回放。
        group.MapPost("/draft/restore", () => Results.Ok(Array.Empty<object>()));
    }

    sealed record DraftInput(int? Revision, string? ChangeId, JsonNode? Draft);
}
