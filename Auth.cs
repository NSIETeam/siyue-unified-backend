using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Security.Cryptography;
namespace Siyue;
public record LoginRequest(string Code);
public record BindRequest(string Code, string? Name = null);
public record DevelopmentLogin(string OpenId, string Key);
public record PasswordLogin(string Account, string Password);
public record TeacherAccountInput(string Account, string Password, string Name);
public record StaffAccountInput(string Account, string Password, string Name, string Role = "teacher", bool MustChangePassword = true);
public record ChangePasswordInput(string CurrentPassword, string NewPassword, string ConfirmPassword);
public record ResetPasswordInput(string Password);
public static class AuthEndpoints
{
    public static void MapAuth(this WebApplication app)
    {
        var a = app.MapGroup("/api/auth").RequireRateLimiting("auth");
        a.MapGet("/status", async (Data db, IConfiguration c, IWebHostEnvironment env, HttpContext ctx) => new { needsBootstrap = !await db.Staff.AnyAsync(x => x.BootstrapKey == "root"), passwordAvailable = c.GetValue<bool>("PasswordAuth:Enabled"), previewAvailable = PreviewAllowed(c, env, ctx) && string.IsNullOrEmpty(c["WeChat:Secret"]) });
        a.MapPost("/password", async (PasswordLogin r, Data db, IConfiguration c, HttpContext ctx) => {
            var (openId, staff, role) = await VerifyPassword(r, db, c);
            if (staff == null) { staff = new Staff { Name = r.Account.Trim().ToLowerInvariant(), Role = role, OpenId = openId }; db.Staff.Add(staff); }
            db.Audits.Add(new Audit { StaffId = staff.Id, Action = "identity.password-login", TargetId = staff.Id });
            await db.SaveChangesAsync();
            return await CreateSession(db, openId, BrowserSession.IsRequest(ctx) ? ctx : null);
        });
        app.MapPost("/api/auth/browser-session", BrowserSession.Restore);
        app.MapPost("/api/auth/browser-logout", BrowserSession.Logout);
        app.MapPost("/api/admin/teacher-accounts", (TeacherAccountInput r, Access a, Data db) => CreateAccount(new(r.Account, r.Password, r.Name), a, db));
        app.MapPost("/api/admin/accounts", (StaffAccountInput r, Access a, Data db) => CreateAccount(r, a, db));
        a.MapPost("/preview", async (Data db, IConfiguration c, IWebHostEnvironment env, HttpContext ctx, IObjects objects) => {
            Guard.That(PreviewAllowed(c, env, ctx), "入口不可用", 404);
            await PreviewData.Ensure(db, objects);
            return await CreateSession(db, "local-preview");
        });
        a.MapPost("/wechat", async (LoginRequest request, Data db, IConfiguration c, IHttpClientFactory clients) => {
            Guard.That(request.Code.Length is > 0 and < 512, "无效登录凭证");
            var secret = c["WeChat:Secret"]; var appId = c["WeChat:AppId"];
            Guard.That(!string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(appId), "服务器尚未配置微信登录，请联系管理员", 503);
            using var result = await clients.CreateClient("wechat").GetAsync("https://api.weixin.qq.com/sns/jscode2session?appid=" + Uri.EscapeDataString(appId!) + "&secret=" + Uri.EscapeDataString(secret!) + "&js_code=" + Uri.EscapeDataString(request.Code) + "&grant_type=authorization_code");
            result.EnsureSuccessStatusCode(); using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            Guard.That(json.RootElement.TryGetProperty("openid", out var openId) && !string.IsNullOrEmpty(openId.GetString()), "微信登录失败，请重新登录", 401);
            return await CreateSession(db, openId.GetString()!);
        });
        a.MapPost("/development", async (DevelopmentLogin r, Data db, IConfiguration c, IWebHostEnvironment env) => {
            var key = c["DevelopmentAuthKey"];
            Guard.That((env.IsDevelopment() || env.IsEnvironment("Testing")) && !string.IsNullOrEmpty(key) && Secrets.Equal(r.Key, key), "入口不可用", 404);
            return await CreateSession(db, "development:" + Guard.Name(r.OpenId));
        });
        a.MapPost("/bind", async (BindRequest r, Data db, HttpContext ctx) => {
            var session = await PendingSession(db, ctx); var hash = Secrets.Hash(r.Code.Trim());
            await using var tx = await db.Database.BeginTransactionAsync();
            var invite = await db.Invites.SingleOrDefaultAsync(x => x.CodeHash == hash && !x.Used && x.ExpiresAt > Clock.Now) ?? throw new ApiException(400, "邀请码无效、已使用或已过期");
            var changed = await db.Invites.Where(x => x.Id == invite.Id && !x.Used).ExecuteUpdateAsync(s => s.SetProperty(x => x.Used, true));
            Guard.That(changed == 1, "邀请码已被使用", 409);
            var staff = await db.Staff.FindAsync(invite.StaffId) ?? throw new ApiException(400, "身份不存在");
            Guard.That(staff.Enabled && staff.OpenId == null, "该身份已绑定或停用", 409);
            Guard.That(!await db.Staff.AnyAsync(x => x.OpenId == session.OpenId), "微信账号已经绑定身份", 409);
            staff.OpenId = session.OpenId; session.StaffId = staff.Id;
            db.Audits.Add(new Audit { StaffId = staff.Id, Action = "identity.bind", TargetId = staff.Id });
            await db.SaveChangesAsync(); await tx.CommitAsync(); return Profile(staff);
        });
        a.MapPost("/bootstrap", async (BindRequest r, Data db, HttpContext ctx, IConfiguration c) => {
            var s = await PendingSession(db, ctx); var code = c["BootstrapCode"];
            Guard.That(!string.IsNullOrWhiteSpace(code) && Secrets.Equal(r.Code, code), "初始化码无效", 403);
            Guard.That(!await db.Staff.AnyAsync(x => x.BootstrapKey == "root"), "系统已经初始化", 409);
            var u = new Staff { Name = Guard.Name(r.Name ?? "管理员"), OpenId = s.OpenId, Role = "admin", BootstrapKey = "root" };
            db.Staff.Add(u); s.StaffId = u.Id; await db.SaveChangesAsync(); return Profile(u);
        });
        app.MapPost("/api/account/password", async(ChangePasswordInput r,Access access,Data db,HttpContext ctx)=>{
            var uid=access.User.Id;await using var tx=await db.Database.BeginTransactionAsync();
            var p=await db.PasswordAccounts.SingleOrDefaultAsync(p=>p.StaffId==uid)??throw new ApiException(400,"此账号使用微信登录，无需修改账号密码");
            Guard.That(r.NewPassword is {Length:>=8 and <=256}&&r.NewPassword==r.ConfirmPassword,"请输入8–256位新密码，并确保两次输入一致");
            Guard.That(PasswordCredentials.Verify(r.CurrentPassword??"",p.PasswordHash),"当前密码不正确，请重新输入；忘记密码可联系管理员重置",400);
            Guard.That(r.NewPassword!="sikejiaoyu"&&!PasswordCredentials.Verify(r.NewPassword,p.PasswordHash),"新密码不能与初始密码或当前密码相同");
            var old=p.PasswordHash;var next=PasswordCredentials.Hash(r.NewPassword);
            Guard.That(await db.PasswordAccounts.Where(x=>x.Id==p.Id&&x.PasswordHash==old).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.PasswordHash,next).SetProperty(x=>x.MustChangePassword,false))==1,"密码已被调整，请重新登录后再修改",409);
            await db.Sessions.Where(s=>s.StaffId==uid).ExecuteDeleteAsync();
            await WrongPrintMcp.RevokeForPasswordChange(db, uid);
            db.Audits.Add(new Audit{StaffId=uid,Action="identity.password-change",TargetId=uid});await db.SaveChangesAsync();
            var staff=await db.Staff.SingleAsync(s=>s.Id==uid);var result=await CreateSession(db,staff.OpenId!,BrowserSession.IsRequest(ctx)?ctx:null);await tx.CommitAsync();return result;
        }).RequireRateLimiting("auth");
        app.MapPost("/api/admin/accounts/{id:guid}/reset-password",async(Guid id,ResetPasswordInput r,Access access,Data db)=>{
            access.Admin();Guard.That(id!=access.User.Id,"修改自己的密码请使用设置中的修改密码");
            Guard.That(r.Password is {Length:>=8 and <=256},"重置密码需为8–256位");
            await using var tx=await db.Database.BeginTransactionAsync();
            var p=await db.PasswordAccounts.SingleOrDefaultAsync(p=>p.StaffId==id)??throw new ApiException(404,"该人员还没有姓名登录账号，请先创建账号");
            Guard.That(await db.Staff.AnyAsync(s=>s.Id==id&&s.Enabled),"该账号已停用，请先核实账号状态",409);
            await db.PasswordAccounts.Where(x=>x.Id==p.Id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.PasswordHash,PasswordCredentials.Hash(r.Password)).SetProperty(x=>x.MustChangePassword,true));
            await db.Sessions.Where(s=>s.StaffId==id).ExecuteDeleteAsync();
            await WrongPrintMcp.RevokeForPasswordChange(db, id);
            db.Audits.Add(new Audit{StaffId=access.User.Id,Action="identity.password-reset",TargetId=id});await db.SaveChangesAsync();await tx.CommitAsync();
            return Results.Ok(new{message="密码已重置，该人员下次登录须先修改密码"});
        });
        async Task<object> Me(Access access, Data db) => new { access.User.Id, access.User.Name, access.User.Role,
            mustChangePassword = await db.PasswordAccounts.AnyAsync(p => p.StaffId == access.User.Id && p.MustChangePassword) };
        app.MapGet("/api/me", Me);
        app.MapGet("/api/v1/me", Me);
        app.MapPost("/api/logout", async (Data db, HttpContext ctx) => { var hash = Secrets.Hash(ctx.Request.Headers.Authorization.ToString()[7..]); await db.Sessions.Where(x => x.TokenHash == hash).ExecuteDeleteAsync(); return Results.NoContent(); });
    }
    internal static async Task<(string OpenId, Staff? Staff, string Role)> VerifyPassword(PasswordLogin input, Data db, IConfiguration config)
    {
        Guard.That(config.GetValue<bool>("PasswordAuth:Enabled"), "账号登录未开启", 404);
        Guard.That(input.Account != null && input.Account.Length <= 100 && input.Password != null && input.Password.Length is > 0 and <= 256, "账号或密码错误", 401);
        var account = input.Account!.Trim().ToLowerInvariant();
        var credential = await db.PasswordAccounts.SingleOrDefaultAsync(x => x.Account == account);
        var role = account switch { "test_admin" => "admin", "test_teacher" => "teacher", _ => "" };
        var hash = credential?.PasswordHash ?? (role.Length > 0 ? config[role == "teacher" ? "PasswordAuth:TeacherHash" : "PasswordAuth:AdminHash"] : null);
        Guard.That(PasswordCredentials.Verify(input.Password!, hash), "账号或密码错误", 401);
        var openId = "password:" + account;
        var staff = credential == null ? await db.Staff.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.OpenId == openId) : await db.Staff.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.Id == credential.StaffId);
        Guard.That(credential == null || staff != null, "账号已停用", 403);
        Guard.That(staff == null || staff.Enabled && !staff.Archived, "账号已停用", 403);
        return (openId, staff, role);
    }

    static async Task<IResult> CreateAccount(StaffAccountInput r, Access a, Data db)
    {
        a.Admin();
        var account = (r.Account ?? "").Trim().ToLowerInvariant();
        Guard.That(System.Text.RegularExpressions.Regex.IsMatch(account, @"^[\p{L}\p{N}_·.-]{2,50}$"), "账号请填写教师姓名（2–50个字，可含数字及下划线）；同名请加以区分");
        Guard.That(account is not "test_admin" and not "test_teacher", "该账号为系统保留账号", 409);
        Guard.That(r.Role is "teacher" or "admin", "请选择教师或管理员（含店长）");
        Guard.That(r.Password != null && r.Password.Length is >= 8 and <= 256, "密码需为8–256位");
        Guard.That(!await db.PasswordAccounts.AnyAsync(x => x.Account == account) && !await db.Staff.IgnoreQueryFilters().AnyAsync(x => x.OpenId == "password:" + account), "账号已存在", 409);
        var staff = new Staff { Name = Guard.Name(r.Name), Role = r.Role, OpenId = "password:" + account };
        db.Staff.Add(staff);
        db.PasswordAccounts.Add(new PasswordAccount { Account = account, StaffId = staff.Id, MustChangePassword = r.MustChangePassword, PasswordHash = PasswordCredentials.Hash(r.Password!) });
        db.Audits.Add(new Audit { StaffId = a.User.Id, Action = "identity." + (r.Role == "admin" ? "admin" : "teacher") + "-account.create", TargetId = staff.Id });
        await db.SaveChangesAsync();
        return Results.Ok(new { staff.Id, staff.Name, staff.Role, account });
    }
    static object Profile(Staff u) => new { u.Id, u.Name, u.Role };
    static bool PreviewAllowed(IConfiguration c, IWebHostEnvironment env, HttpContext ctx) => env.IsDevelopment() && c.GetValue<bool>("DevelopmentPreview") && c["Database:Provider"] == "sqlite" && ctx.Connection.RemoteIpAddress != null && System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress) && ctx.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]";
    static async Task<object> CreateSession(Data db, string openId, HttpContext? browser = null)
    {
        var u = await db.Staff.SingleOrDefaultAsync(x => x.OpenId == openId);
        Guard.That(u == null || u.Enabled, "账号已停用", 403); var token = Secrets.New();
        var expiresAt = Clock.Now.AddDays(7);
        db.Sessions.Add(new Session { TokenHash = Secrets.Hash(token), OpenId = openId, StaffId = u?.Id, ExpiresAt = expiresAt });
        await db.SaveChangesAsync();
        if (browser != null) BrowserSession.Issue(browser, token, expiresAt, clearLegacy: true);
        return new { token, user = u == null ? null : new { u.Id,u.Name,u.Role,mustChangePassword=await db.PasswordAccounts.AnyAsync(p=>p.StaffId==u.Id&&p.MustChangePassword) } };
    }
    static async Task<Session> PendingSession(Data db, HttpContext ctx)
    {
        var value = ctx.Request.Headers.Authorization.ToString(); Guard.That(value.StartsWith("Bearer "), "请先微信登录", 401);
        var hash = Secrets.Hash(value[7..]); var s = await db.Sessions.SingleOrDefaultAsync(x => x.TokenHash == hash && x.ExpiresAt > Clock.Now) ?? throw new ApiException(401, "登录已过期");
        Guard.That(s.StaffId == null, "当前微信已绑定身份", 409); return s;
    }
}

public static class PasswordCredentials
{
    public static string Hash(string password) {
        var salt = RandomNumberGenerator.GetBytes(16);
        return "v1:" + Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32));
    }
    public static bool Verify(string password, string? stored) {
        if (stored == null) return false;
        try {
            var parts = stored.Split(':'); if (parts.Length != 3 || parts[0] != "v1") return false;
            var salt = Convert.FromBase64String(parts[1]); var expected = Convert.FromBase64String(parts[2]);
            if (salt.Length != 16 || expected.Length != 32) return false;
            return CryptographicOperations.FixedTimeEquals(expected, Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32));
        } catch (FormatException) { return false; }
    }
}
