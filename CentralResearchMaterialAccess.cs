using Microsoft.EntityFrameworkCore;

namespace Siyue;

// This scope is deliberately limited to teaching material operations. It never authorizes
// Class(), students, marks, attendance, accounts, printing devices, or print submission.
public static class CentralResearchMaterialAccess
{
    public static async Task<bool> Allowed(Data db, HttpContext? context)
    {
        if (context == null || context.Request.Query["central"] != "1" || !MaterialRoute(context.Request)) return false;
        if (context.Items["central-material-authorized"] is bool cached) return cached;
        var actor = context.Items["actor"] as Actor;
        var allowed = actor?.Role == "admin" && await db.Staff.AnyAsync(s => s.Id == actor.Id && s.Enabled && s.Role == "admin");
        context.Items["central-material-authorized"] = allowed; return allowed;
    }

    static bool MaterialRoute(HttpRequest request)
    {
        var p = request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (p.Length < 2 || p[0] != "api") return false;
        var get = HttpMethods.IsGet(request.Method); var post = HttpMethods.IsPost(request.Method);
        if (!get && !post) return false;
        if (p[1] == "lectures" && p.Length == 2) return post;
        if (p[1] == "previews") return (p.Length == 4 || get && p.Length == 5 && p[4] == "file") && p[2] == "handout" && Guid.TryParse(p[3], out _);
        if (p[1] == "print-files") return get && p.Length == 5 && p[2] == "source" && p[3] is "book" or "handout" && Guid.TryParse(p[4], out _);
        if (p.Length < 3 || !Guid.TryParse(p[2], out _)) return false;
        return p[1] switch {
            "books" => p.Length == 3 ? get : p.Length == 4 && (p[3] == "page-preview" || post && p[3] is "retry" or "confirm" or "page-split" or "publish-library"),
            "courses" => p.Length == 4 && (p[3] == "books" || get && p[3] is "lectures" or "materials") || get && p.Length == 6 && p[3] == "materials" && Guid.TryParse(p[4], out _) && p[5] == "file",
            "lectures" => post && p.Length == 4 && p[3] == "handouts",
            "handouts" => p.Length == 3 ? get : p.Length == 4 && (post && p[3] is "edit" or "verify-selected" or "confirm-all" or "publish" or "retry" or "regions")
                || p.Length == 5 && p[3] == "regions" && (get && p[4] == "history" || post && p[4] == "undo")
                || get && p.Length == 6 && p[3] == "regions" && Guid.TryParse(p[4], out _) && int.TryParse(p[5], out _),
            _ => false
        };
    }
}
