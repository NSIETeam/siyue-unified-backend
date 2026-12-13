using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace Siyue;

public record WrongPrintMcpExchange(string Code);

public static class WrongPrintMcp
{
    const string Path = "/api/wrong-print-mcp";
    const string Keys = Path + "/keys";
    const string BasicLimit = "wrong-print-mcp-basic";
    const string CodePrefix = "sypc_";
    const string TokenPrefix = "sypm_";
    // These internal scopes are deliberately outside the general Agent scope catalog.
    const string PendingScope = """["wrong-print-mcp:pending"]""";
    const string ActiveScope = """["wrong-print-mcp:active"]""";
    static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static void AddWrongPrintMcp(this IServiceCollection services)
    {
        services.AddMcpServer(options => {
            options.ServerInfo = new() { Name = "siyue-wrong-print", Version = "1.0.0" };
            options.ServerInstructions = "按班级、课程和学生查询错题，导出后确认文档、打印机、份数和单双面，再提交打印。submitted 表示已交给打印机。";
        }).WithHttpTransport(options => options.Stateless = true).WithTools<WrongPrintMcpTools>();
        services.AddRateLimiter(options => options.AddPolicy(BasicLimit, ctx =>
            AuthenticationHeaderValue.TryParse(ctx.Request.Headers.Authorization.ToString(), out var auth) &&
            auth.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)
                ? RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new() {
                    PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
                })
                : RateLimitPartition.GetNoLimiter("non-basic")));
    }

    public static bool IsTransport(HttpContext ctx) =>
        string.Equals(ctx.Request.Path.Value?.TrimEnd('/'), Path, StringComparison.OrdinalIgnoreCase);

    public static async Task Authorize(HttpContext ctx, RequestDelegate next)
    {
        if (!IsTransport(ctx) || !HttpMethods.IsPost(ctx.Request.Method)) { await next(ctx); return; }
        RequireSecureTransport(ctx);
        var feature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = 64 * 1024;

        using var global = ctx.RequestServices.GetRequiredService<AutomationAdmission>().Global();
        if (!global.IsAcquired) { await Automation.RejectBusy(ctx); return; }

        var db = ctx.RequestServices.GetRequiredService<Data>();
        var raw = ctx.Request.Headers.Authorization.ToString();
        Staff staff;
        try { staff = await Authenticate(raw, ctx, db); }
        catch (ApiException e) when (e.Status == 401) {
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"siyue-wrong-print\", charset=\"UTF-8\"";
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { message = e.Message, code = "UNAUTHENTICATED", traceId = ctx.TraceIdentifier });
            return;
        }
        var admission = ctx.RequestServices.GetRequiredService<AutomationAdmission>();
        using var owner = admission.Owner(staff.Id);
        using var rate = admission.Rate(staff.Id);
        if (!owner.IsAcquired || !rate.IsAcquired) { await Automation.RejectBusy(ctx); return; }

        ctx.Items["actor"] = new Actor(staff.Id, staff.Name, staff.Role);
        await next(ctx);
    }

    static void RequireSecureTransport(HttpContext ctx)
    {
        var env = ctx.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var local = (env.IsDevelopment() || env.IsEnvironment("Testing")) &&
            ctx.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]" &&
            (ctx.Connection.RemoteIpAddress is IPAddress ip ? IPAddress.IsLoopback(ip) : env.IsEnvironment("Testing"));
        Guard.That(ctx.Request.IsHttps || local, "MCP 接入需要 HTTPS", 403);
        var origin = ctx.Request.Headers.Origin;
        Guard.That(origin.Count == 0 || origin.Count == 1 &&
            string.Equals(origin[0], $"{ctx.Request.Scheme}://{ctx.Request.Host}", StringComparison.OrdinalIgnoreCase),
            "MCP 请求来源无效", 403);
    }

    static async Task<Staff> Authenticate(string raw, HttpContext ctx, Data db)
    {
        if (AuthenticationHeaderValue.TryParse(raw, out var header)) {
            if (header.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) {
                var login = ParseBasic(header.Parameter);
                if (login != null) {
                    var identity = await AuthEndpoints.VerifyPassword(login, db, ctx.RequestServices.GetRequiredService<IConfiguration>());
                    if (identity.Staff != null) {
                        await RequireChangedPassword(db, identity.Staff.Id, ctx.RequestAborted);
                        return identity.Staff;
                    }
                }
            }
            if (header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && HasPrefix(header.Parameter, TokenPrefix)) {
                var digest = Secrets.Hash(header.Parameter!);
                var now = Clock.Now;
                var staff = await (from key in Grants(db)
                    join user in db.Staff.AsNoTracking() on key.StaffId equals user.Id
                    where key.TokenHash == digest && key.ScopesJson == ActiveScope && key.RevokedAt == null &&
                        key.ExpiresAt > now && user.Enabled
                    select user).SingleOrDefaultAsync(ctx.RequestAborted);
                if (staff != null) {
                    await RequireChangedPassword(db, staff.Id, ctx.RequestAborted);
                    return staff;
                }
            }
        }
        throw new ApiException(401, "账号密码或 MCP 接入令牌无效");
    }

    static PasswordLogin? ParseBasic(string? value)
    {
        if (value is not { Length: > 0 and <= 2048 }) return null;
        try {
            var decoded = Utf8.GetString(Convert.FromBase64String(value));
            var separator = decoded.IndexOf(':');
            return separator > 0 ? new(decoded[..separator], decoded[(separator + 1)..]) : null;
        } catch (FormatException) { return null; }
        catch (DecoderFallbackException) { return null; }
    }

    static bool HasPrefix(string? value, string prefix) =>
        value?.Length == prefix.Length + 64 && value.StartsWith(prefix, StringComparison.Ordinal);

    static IQueryable<AutomationCredential> Grants(Data db) =>
        db.AutomationCredentials.Where(x => x.ScopesJson == PendingScope || x.ScopesJson == ActiveScope);

    static async Task RequireChangedPassword(Data db, Guid staffId, CancellationToken ct) =>
        Guard.That(!await db.PasswordAccounts.AnyAsync(p => p.StaffId == staffId && p.MustChangePassword, ct),
            "首次登录或密码已重置，请先在工作台修改密码", 428);

    public static Task RevokeForPasswordChange(Data db, Guid staffId)
    {
        var now = Clock.Now;
        return Grants(db).Where(x => x.StaffId == staffId && x.RevokedAt == null && x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now));
    }

    public static void MapWrongPrintMcp(this WebApplication app)
    {
        app.MapMcp(Path).RequireRateLimiting(BasicLimit);
        app.MapGet(Keys, async (Access access, Data db, CancellationToken ct) => {
            var staffId = access.User.Id;
            var now = Clock.Now;
            return await Grants(db).AsNoTracking().Where(x => x.StaffId == staffId && x.RevokedAt == null && x.ExpiresAt > now)
                .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Id, x.CreatedAt, x.ExpiresAt, redeemed = x.ScopesJson == ActiveScope }).ToArrayAsync(ct);
        });
        app.MapPost(Keys, async (HttpContext ctx, Access access, Data db, CancellationToken ct) => {
            RequireSecureTransport(ctx);
            var staffId = access.User.Id;
            var code = CodePrefix + Secrets.New();
            var key = new AutomationCredential {
                StaffId = staffId, Name = "错题打印 MCP", ScopesJson = PendingScope,
                TokenHash = Secrets.Hash(code), ExpiresAt = Clock.Now.AddMinutes(10)
            };
            db.AutomationCredentials.Add(key);
            db.Audits.Add(new Audit { StaffId = staffId, Action = "wrong-print-mcp.code.create", TargetId = key.Id });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { key.Id, code, key.ExpiresAt });
        }).RequireRateLimiting("auth");
        app.MapDelete(Keys + "/{id:guid}", async (Guid id, Access access, Data db, CancellationToken ct) => {
            var staffId = access.User.Id;
            var now = Clock.Now;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var owned = Grants(db).Where(x => x.Id == id && x.StaffId == staffId);
            var changed = await owned.Where(x => x.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
            if (changed == 0) Guard.That(await owned.AnyAsync(ct), "接入授权不存在", 404);
            if (changed == 1) {
                db.Audits.Add(new Audit { StaffId = staffId, Action = "wrong-print-mcp.revoke", TargetId = id });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        app.MapPost("/api/auth/wrong-print-mcp/exchange", Exchange).RequireRateLimiting("auth");
    }

    static async Task<IResult> Exchange(WrongPrintMcpExchange input, HttpContext ctx, Data db, CancellationToken ct)
    {
        RequireSecureTransport(ctx);
        var code = input.Code.Trim();
        const string invalid = "一次性密钥无效、已使用或已过期";
        Guard.That(HasPrefix(code, CodePrefix), invalid, 401);
        var codeHash = Secrets.Hash(code);
        var token = TokenPrefix + Secrets.New();
        var tokenHash = Secrets.Hash(token);
        var now = Clock.Now;
        var expiresAt = now.AddDays(30);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Replace the digest on the same row so retries and concurrent exchanges cannot issue another token.
        var changed = await Grants(db).Where(x => x.TokenHash == codeHash && x.ScopesJson == PendingScope &&
            x.RevokedAt == null && x.ExpiresAt > now && db.Staff.Any(u => u.Id == x.StaffId && u.Enabled) &&
            !db.PasswordAccounts.Any(p => p.StaffId == x.StaffId && p.MustChangePassword))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.TokenHash, tokenHash)
                .SetProperty(x => x.ScopesJson, ActiveScope).SetProperty(x => x.ExpiresAt, expiresAt), ct);
        Guard.That(changed == 1, invalid, 401);
        var grant = await Grants(db).AsNoTracking().SingleAsync(x => x.TokenHash == tokenHash, ct);
        db.Audits.Add(new Audit { StaffId = grant.StaffId, Action = "wrong-print-mcp.code.exchange", TargetId = grant.Id });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { grant.Id, token, expiresAt });
    }
}
