using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using SignalLab;

var builder = WebApplication.CreateBuilder(args);
// 独立启动 API 时也先执行幂等迁移，与 Worker 共用迁移锁。
Store.Init();
builder.WebHost.UseUrls(Store.Validation ? "http://127.0.0.1:5289" : "http://127.0.0.1:5288");
builder.Services.AddAuthentication("local").AddCookie("local", o =>
{
    o.Cookie.Name = Store.Validation ? "SignalLab.Validation" : "SignalLab.Session"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromHours(12);
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", _ => RateLimitPartition.GetFixedWindowLimiter("local", _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddSignalR();
builder.Services.AddHostedService<LiveUpdates>();
// 交易台只创建一个实例，后台任务和管理接口共用开关、报价及并发保护。
builder.Services.AddSingleton<TradingDesk>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TradingDesk>());
// 独立的本机进程负责微信投递。隔离验证库只允许测试程序通过模拟 HTTP 处理器消费。
if (!Store.Validation) builder.Services.AddHostedService<PushPlusService>();
var app = builder.Build();
// 只接受本机请求，禁止 DNS 重绑定及跨站控制台操作。
app.Use(async (ctx, next) =>
{
    var req = ctx.Request;
    if (!IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress ?? IPAddress.None) ||
       req.Host.Host is not ("127.0.0.1" or "localhost") ||
       (req.Headers.Origin.Count > 0 && req.Headers.Origin.ToString() != $"{req.Scheme}://{req.Host}") ||
       (req.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(req.Method) && req.Headers["X-Signal"] != "1"))
    {
        ctx.Response.StatusCode = 403; return;
    }
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    if (req.Path.StartsWithSegments("/api")) ctx.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (ArgumentException e) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { error = e.Message }); }
    catch (Exception e) when (!ctx.Response.HasStarted)
    {
        app.Logger.LogError(e, "请求失败 {Path}", req.Path);
        ctx.Response.StatusCode = 500; await ctx.Response.WriteAsJsonAsync(new { error = "服务暂时不可用，请检查本机数据库和日志" });
    }
});
app.UseDefaultFiles(); app.UseStaticFiles(); app.UseRouting();
app.UseRateLimiter(); app.UseAuthentication(); app.UseAuthorization();
app.MapHub<LiveHub>("/live").RequireAuthorization();
// 查询管理员初始化状态，不向浏览器提供密码哈希。
app.MapGet("/api/session", (HttpContext ctx) =>
{
    using var db = Store.Open();
    return new { ready = db.Get("admin") != null, logged = ctx.User.Identity?.IsAuthenticated == true };
});
// 首次设置单管理员密码，后续只校验慢哈希。并发初始化由唯一键保护。
app.MapPost("/api/login", async (Login input, HttpContext ctx) =>
{
    if (input.Password is not { Length: >= 10 and <= 128 }) return Results.BadRequest(new { error = "密码长度需为 10 到 128 位" });
    using var db = Store.Open();
    var hash = db.Get("admin");
    var hasher = new PasswordHasher<string>();
    if (hash == null && input.Create)
        db.Execute("INSERT INTO settings(k,v) VALUES('admin',@v)", new { v = hasher.HashPassword("admin", input.Password) });
    else if (hash == null || input.Create || hasher.VerifyHashedPassword("admin", hash, input.Password) == PasswordVerificationResult.Failed)
        return Results.Json(new { error = "登录失败，请核对密码或刷新页面" }, statusCode: 401);
    await ctx.SignInAsync("local", new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "local")));
    db.Log("登录", "管理员已登录"); return Results.Ok();
}).RequireRateLimiting("login");
var api = app.MapGroup("/api").RequireAuthorization();
// 结束当前会话，不影响独立采集进程。
api.MapPost("/logout", async (HttpContext ctx) => await ctx.SignOutAsync("local"));
// 监控页聚合快照，行情图仅采用已收盘 K 线。
api.MapGet("/state", Dashboard.Read);
// 版本列表和历史回滚入口。
api.MapGet("/strategies", () => { using var db = Store.Open(); return db.Versions(); });
// 新建策略或追加新版本，旧版本不会被覆盖。
api.MapPost("/strategies", (Draft input) =>
{
    using var db = Store.Open(); using var tx = db.BeginTransaction();
    var id = Store.SaveRule(db, tx, input.Sid, input.Rule);
    tx.Commit(); return new { id };
});
// 只有成功回测且存在可判定样本的版本才可以手动激活。
api.MapPost("/strategies/{id:int}/switch", (int id, Switch input) =>
{
    using var db = Store.Open();
    var v = db.Versions().SingleOrDefault(x => x.Id == id) ?? throw new ArgumentException("策略版本不存在");
    if (input.Notify == true && v.Rule.R2?.Delivery == "LOG_ONLY")
        throw new ArgumentException("S4 仅记录信号，不能开启通知");
    if (input.Active == true && v.Tested == null) throw new ArgumentException("请先完成该版本回测，至少要有一个可判定样本");
    using var tx = db.BeginTransaction();
    if (input.Active != null) db.Execute("UPDATE strategies SET active_id=@vid WHERE id=@sid", new { v.Sid, vid = input.Active.Value ? (int?)id : null }, tx);
    if (input.Notify != null) db.Execute("UPDATE strategies SET notify=@notify WHERE id=@sid", new { v.Sid, input.Notify }, tx);
    db.Log("发布", $"{v.Rule.Name} v{v.Rev} " + Store.Pack(input), tx);
    tx.Commit(); return Results.Ok();
});
// 提交回测，Worker 持久化队列重启可恢复。
api.MapPost("/runs", (RunRequest req) =>
{
    using var db = Store.Open(); req.Check(db.Versions());
    var id = db.ExecuteScalar<int>("INSERT INTO runs(created,request_json,status) VALUES(@ts,@json,'queued');SELECT LAST_INSERT_ID()", new { ts = Engine.Now, json = Store.Pack(req) });
    return new { id };
});
// 回测任务支持按条件查询和按页回溯。
api.MapGet("/runs", Lists.Runs);
// 按编号读取完整成绩，包括按行情分组的样本、区间和连胜连败。
api.MapGet("/runs/{id:int}", (int id) =>
{
    using var db = Store.Open();
    return Results.Content(db.ExecuteScalar<string>("SELECT results FROM runs WHERE id=@id", new { id }) ?? "[]", "application/json");
});
// 窗口明细与统计按同一目标时间范围和同一策略结算标准查询。
api.MapGet("/signals", Lists.Signals);
// 诊断按不可变版本回放决策快照，同时返回区间拦截统计和未命中窗口。
api.MapGet("/diagnostics", Diagnostics.Read);
// 分开查看 BTC5-R2 提醒等级、各渠道可确认的投递结果和去重后的策略总计。
api.MapGet("/statistics/r2", R2Report.Read);
api.MapGet("/statistics", (bool? active, long? start, long? end) =>
{
    using var db = Store.Open();
    var rows = Reporting.Read(db, new(start, end), active ?? false);
    // 兼容旧版信号卡片使用的 version_id 字段。
    return rows.Select(r => new { version_id = r.VersionId, r.Name, r.Rev, r.N, r.Total, r.Wins, r.Losses, r.Accuracy, r.ErrorRate, r.Pending, r.Ties, r.Conflicts });
});
// 通知触发、暂停和恢复持久化到同一策略，清除尚未领取的方向通知。
api.MapPost("/policy", (Policy policy) =>
{
    using var db = Store.Open(); policy.Check(db.Versions());
    using var tx = db.BeginTransaction(); db.Put("policy", Store.Pack(policy), tx);
    if (policy.Paused) QueueStore.Cancel(db, tx, pause: true);
    db.Log("通知", Store.Pack(policy), tx); tx.Commit(); return Results.Ok();
});
// 独立修改本机展示选项，关闭通道后不补发关闭前的积压消息。
api.MapPost("/desktop", (DesktopSettings options) =>
{
    options.Check();
    using var db = Store.Open();
    using var tx = db.BeginTransaction();
    db.Put("desktop", Store.Pack(options), tx);
    QueueStore.Cancel(db, tx, off: options);
    db.Log("桌面通知", Store.Pack(options), tx);
    tx.Commit();
    return options;
});
// 单独写入微信配置。接口、审计及状态快照都不返回令牌。
api.MapPost("/pushplus", (PushPlusChange input) =>
{
    using var db = Store.Open();
    using var tx = db.BeginTransaction();
    var next = PushPlusSettings.Load(db, tx, editing: true).Change(input.Action, input.Token);
    next.Save(db, tx);
    tx.Commit();
    return next.Status();
});
// 独立更新微信重试与线路，保留发件令牌及原自动推送开关。
api.MapPost("/pushplus/options", (PushOptionsChange input) =>
{
    using var db = Store.Open();
    using var tx = db.BeginTransaction();
    var next = PushPlusSettings.Load(db, tx, editing: true).Configure(
        input.Options ?? throw new ArgumentException("请填写微信高级设置"), input.SecretKey, input.ClearSecret);
    next.Save(db, tx, advanced: true);
    tx.Commit();
    return next.Status();
});
// 分开读取指定消息的发送与查询流水，列表无需传输大量历史明细。
api.MapGet("/pushplus/history/{id:long}", (long id) => PushQueue.History(id));
// 管理员主动发起的一条微信测试，不受托盘状态影响，不会开启自动推送。
api.MapPost("/pushplus/test", () =>
{
    using var db = Store.Open();
    if (long.TryParse(db.Get("clock"), out var offset)) Engine.Sync(offset);
    var now = Engine.Now;
    if (!QueueStore.Enqueue(db, null, "test", now, now + 60000, "Signal Lab · 微信推送测试",
        $"这是一条微信通道测试消息，不代表行情预测。\n北京时间 {DateTimeOffset.FromUnixTimeMilliseconds(now).ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss}",
        PushPlusSettings.Channel))
        throw new ArgumentException("请先保存 PushPlus 令牌");
    return new { id = db.ExecuteScalar<long>("SELECT LAST_INSERT_ID()") };
});
// 明确标记的本机测试，未指定时只测试启用的桌面通道。
api.MapPost("/test", (string? channel) =>
{
    if (channel is not (null or "native" or "floating")) throw new ArgumentException("未知桌面通知方式");
    using var db = Store.Open();
    if (long.TryParse(db.Get("clock"), out var offset)) Engine.Sync(offset);
    var now = Engine.Now;
    if (!long.TryParse(db.Get("tray"), out var beat) || Math.Abs(now - beat) > 35000)
        throw new ArgumentException("桌面托盘离线，请先运行启动脚本");
    if (!QueueStore.Enqueue(db, null, "test", now, now + 60000, "Signal Lab · 通知测试",
        "这是本机测试，不代表行情预测。\n点击查看消息详情，检查通知方式和投递结果。", channel))
        throw new ArgumentException("请先开启要测试的通知方式");
    return Results.Ok(new { target = now });
});
// 分页查询投递记录、运行日志及可用分类。
api.MapGet("/messages", Lists.Messages);
api.MapGet("/logs", Lists.Logs);
api.MapGet("/log-categories", Lists.Categories);
// 交易控制台及钱包操作沿用本机管理员鉴权和防跨站校验。
api.MapGet("/market", (TradingDesk desk) => desk.Read());
api.MapPost("/market/change", (TradingChange input, TradingDesk desk, CancellationToken ct) => desk.Change(input, ct));
// 官方场次展示与可提交的手动报价分离，确认接口只收一次性编号。
api.MapGet("/market/round", (Guid revision, TradingDesk desk, CancellationToken ct) => desk.Market(revision, ct));
api.MapPost("/market/preview", (PriceRequest input, TradingDesk desk, CancellationToken ct) => desk.Preview(input, ct));
api.MapPost("/market/confirm", (ConfirmTrade input, TradingDesk desk) => desk.Confirm(input));
// 查询、手动同步与异常核对均不会重发实盘买单。
api.MapGet("/orders", Lists.Orders);
api.MapPost("/market/sync", (TradingDesk desk, CancellationToken ct) => desk.Sync(ct));
api.MapPost("/market/review", (ReviewOrder input, TradingDesk desk) => desk.Review(input));
app.Run();

record Login(string Password, bool Create);
// 使用普通类，避免 record 的默认 ToString 输出敏感字段。
sealed class PushPlusChange
{
    public string Action { get; init; } = "";
    public string? Token { get; init; }
}
/// <summary>SecretKey 只允许写入，空值表示沿用，仅显式清除时删除。</summary>
sealed class PushOptionsChange
{
    public PushOptions? Options { get; init; }
    public string? SecretKey { get; init; }
    public bool ClearSecret { get; init; }
}
record Draft(int Sid, Rule Rule);
record Switch(bool? Active, bool? Notify);
/// <summary>已认证浏览器接收刷新事件的连接端点。</summary>
sealed class LiveHub : Hub { }
/// <summary>独立于 Worker 的实时刷新通道，页面断线后由客户端自动重连。</summary>
sealed class LiveUpdates(IHubContext<LiveHub> hub) : BackgroundService
{
    /// <summary>广播轻量刷新事件，数据通过鉴权后的 API 读取。</summary>
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct)) await hub.Clients.All.SendAsync("tick", ct);
    }
}
static class Dashboard
{
    /// <summary>组装行情、布林带、当前指标、服务心跳、策略和最近一次决策。</summary>
    public static object Read(TradingDesk desk)
    {
        using var db = Store.Open();
        var info = db.Query("SELECT k,v FROM settings WHERE k IN ('streamF','streamS','worker','tray','clock','clockAt','restF','restS','baseline')").ToDictionary(x => (string)x.k, x => (string)x.v);
        if (long.TryParse(info.GetValueOrDefault("clock"), out var offset)) Engine.Sync(offset);
        var range = db.QuerySingle("SELECT MIN(t) first,MAX(t) last,COUNT(*) n FROM bars WHERE venue='F' AND symbol=@sym AND period_ms=@ms", new { sym = Engine.Symbol, ms = Engine.Step });
        long end = range.last == null ? 0 : (long)range.last + Engine.Step;
        var bars = db.Bars(end - 160L * Engine.Step, end);
        var spot = db.Bars(end - 4L * Engine.Step, end, "S").ToDictionary(x => x.T);
        var current = Engine.Calculate(bars, bars.Length - 1, spot);
        var chart = bars.Select((b, i) =>
        {
            var f = Engine.Calculate(bars, i, spot)?.Values;
            return new { b.T, b.O, b.H, b.L, b.C, upper = f?["upper"], lower = f?["lower"], ma = f?["ma"] };
        }).Skip(20);
        var latest = db.QueryFirstOrDefault("SELECT * FROM decisions WHERE JSON_LENGTH(hits)>0 ORDER BY target DESC LIMIT 1");
        var decision = db.QueryFirstOrDefault("SELECT * FROM decisions ORDER BY target DESC LIMIT 1");
        return new
        {
            now = Engine.Now,
            info,
            range,
            current,
            chart,
            latest,
            decision,
            policy = Policy.Load(db),
            trading = desk.Badge(),
            desktop = DesktopSettings.Load(db),
            pushplus = PushPlusSettings.Load(db).Status(),
            queue = db.ExecuteScalar<int>("SELECT COUNT(*) FROM outbox WHERE status IN ('queued','leased')"),
            mysql = db.ServerVersion
        };
    }
}
