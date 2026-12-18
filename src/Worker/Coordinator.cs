using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using SignalLab;

/// <summary>按收盘窗口调度。回测任务与采集线程分离，重启后继续处理未完成任务。</summary>
public sealed class Jobs(ILogger<Jobs> logger) : BackgroundService
{
    /// <summary>使用数据库锁保证同一时刻单个执行器，失败只标记本次回测。</summary>
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var db = Store.Open();
                if (db.ExecuteScalar<int>("SELECT GET_LOCK('signal_lab_jobs',0)") == 1)
                {
                    try
                    {
                        var id = db.ExecuteScalar<int?>("SELECT id FROM runs WHERE status IN ('running','queued') ORDER BY id LIMIT 1");
                        if (id != null)
                        {
                            db.Execute("UPDATE runs SET status='running' WHERE id=@id", new { id });
                            try { Research.Run(id.Value, ct); }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                logger.LogError(ex, "回测失败 {Id}", id);
                                db.Execute("UPDATE runs SET status='failed',error_msg=@msg WHERE id=@id", new { id, msg = ex is ArgumentException ? ex.Message : "计算失败，请检查后台日志" });
                            }
                        }
                    }
                    finally { db.Execute("DO RELEASE_LOCK('signal_lab_jobs')"); }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogError(ex, "回测队列暂时不可用"); }
            await Task.Delay(2000, ct);
        }
    }
}

/// <summary>逐窗口决策、结算和健康检查。只对刚刚收盘的行情做实时决策。</summary>
public sealed class Coordinator(ILogger<Coordinator> logger) : BackgroundService
{
    /// <summary>临近收盘时快速轮询，平时降低数据库负载。</summary>
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        long done = 0, beat = 0;
        while (!ct.IsCancellationRequested)
        {
            var now = Engine.Now; var target = Engine.Floor(now);
            try
            {
                using var db = Store.Open();
                if (now - beat >= 10000)
                {
                    db.Put("worker", now.ToString()); beat = now;
                    using (var cleanup = db.BeginTransaction())
                    {
                        QueueStore.Cancel(db, cleanup, expired: true);
                        cleanup.Commit();
                    }
                    Settle(db);
                }
                if (target > done && Decide(db, target))
                {
                    done = target;
                    Settle(db);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "处理窗口失败"); await Task.Delay(3000, ct); }
            await Task.Delay(now - target < 10000 || now - target > Engine.Step - 3000 ? 250 : 2000, ct);
        }
    }

    /// <summary>读取数据快照，刻意不使用目标 K 线，事务写入信号明细、决策原因和发件箱。</summary>
    private static bool Decide(MySqlConnection db, long target)
    {
        var sym = Engine.Symbol; var ms = Engine.Step;
        if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM decisions WHERE target=@target AND symbol=@sym AND period_ms=@ms", new { target, sym, ms }) > 0) return true;
        var policy = Policy.Load(db);
        var start = target - (long)Engine.Warmup * ms;
        var fut = db.Bars(start, target);
        if (fut.Length != Engine.Warmup) return false;
        var spot = db.Bars(start, target, "S").ToDictionary(x => x.T);
        var decision = Engine.Now;
        if (!spot.ContainsKey(target - ms) && decision - target < policy.MaxAge * 1000 - 600) return false;
        var frame = Engine.Calculate(fut, fut.Length - 1, spot, decision);
        if (frame == null) return false;
        var hits = new List<Hit>(); var skipped = new List<string>();
        foreach (var v in db.Versions(true))
        {
            var dir = v.Rule.Predict(frame);
            if (dir == null) skipped.Add(v.Rule.Name);
            else if (dir != 0) hits.Add(new(v.Sid, v.Id, v.Rev, v.Rule.Name, dir.Value, v.Notify, v.Tested?.Accuracy, v.Tested?.N ?? 0));
        }
        using var tx = db.BeginTransaction();
        var vote = policy.Decide(hits.ToArray());
        var expires = target + policy.Ttl * 1000L;
        var offset = long.TryParse(db.Get("clock", tx), out var clock) ? Math.Abs(clock) : long.MaxValue;
        var last = long.TryParse(db.Get("clockAt", tx), out var stamp) ? stamp : 0;
        var midnight = (target + 28800000) / 86400000 * 86400000 - 28800000;
        var reason = hits.Count == 0 ? "未命中" : !vote.Pass ? "未满足通知条件" : policy.Paused ? "已暂停" :
            decision - target > policy.MaxAge * 1000L ? "行情迟到" : Engine.Now >= expires ? "信号过期" :
            offset > 30000 || decision - last > 180000 ? "时钟未通过校验" :
            policy.Daily > 0 && db.ExecuteScalar<int>("SELECT COUNT(*) FROM outbox WHERE kind='signal' AND target>=@midnight", new { midnight }, tx) >= policy.Daily ? "达到每日上限" :
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM outbox WHERE kind='signal' AND target>@since", new { since = target - policy.Cooldown * 1000L }, tx) > 0 ? "冷却中" : "已入队";
        var direction = vote.Conflict ? "⚠ 涨跌冲突" : "预测" + vote.Direction;
        var names = string.Join("、", hits.Where(x => x.Notify).Select(x => $"{x.Name} v{x.Rev} {(x.Direction == 2 ? "双向" : x.Direction == 1 ? "涨" : "跌")} {x.Accuracy:P1}({x.Samples})"));
        var body = $"{Engine.Window(target)} 北京时间 · 永续代理\n{names}\nR {frame.Values["r"]:0.00}  RSI {frame.Values["rsi"]:0.0}  ATR {frame.Values["atr"]:0.00}%";
        var send = reason == "已入队" && QueueStore.Enqueue(db, tx, "signal", target, expires, "BTCUSDT · " + direction, body);
        if (!send && reason == "已入队") reason = "所有通知方式已关闭";
        var snapshot = Store.Pack(new { frame, skipped, version = 1, received = fut[^1].Received });
        db.Execute("INSERT INTO decisions(symbol,period_ms,target,decided,snapshot,hits,reason,body,notified) VALUES(@sym,@ms,@target,@decision,@snapshot,@json,@reason,@body,@send)",
            new { sym, ms, target, decision, snapshot, json = Store.Pack(hits), reason, body, send }, tx);
        foreach (var hit in hits) db.Execute("INSERT INTO signals(version_id,symbol,period_ms,target,direction) VALUES(@vid,@sym,@ms,@target,@dir)",
            new { vid = hit.Version, sym, ms, target, dir = hit.Direction }, tx);
        if (skipped.Count > 0)
        {
            var skipText = string.Join("、", skipped);
            db.Log("缺少指标", skipText[..Math.Min(900, skipText.Length)], tx);
        }
        tx.Commit(); return true;
    }

    /// <summary>补结算所有已到期窗口。已有任一方式成功提醒的窗口只生成一条结算。</summary>
    private static void Settle(MySqlConnection db)
    {
        var rows = db.Query("""
            SELECT d.target,d.hits,d.notified,b.o,b.c FROM decisions d JOIN bars b
            ON b.symbol=d.symbol AND b.period_ms=d.period_ms AND b.t=d.target AND b.venue='F'
            WHERE d.outcome IS NULL AND d.symbol=@sym AND d.period_ms=@ms AND d.target+@ms<=@now ORDER BY d.target LIMIT 100
            """, new { sym = Engine.Symbol, ms = Engine.Step, now = Engine.Now });
        foreach (var row in rows)
        {
            long target = row.target;
            decimal o = row.o, c = row.c;
            int outcome = Math.Sign(c - o);
            using var tx = db.BeginTransaction();
            int n = db.Execute("UPDATE decisions SET outcome=@outcome,open_price=@o,close_price=@c,settled=@now WHERE symbol=@sym AND period_ms=@ms AND target=@target AND outcome IS NULL",
                new { sym = Engine.Symbol, ms = Engine.Step, outcome, target, o, c, now = Engine.Now }, tx);
            if (n == 1 && Convert.ToBoolean((object)row.notified) && Policy.Load(db, tx).Settle &&
                db.ExecuteScalar<int>("SELECT COUNT(*) FROM outbox WHERE kind='signal' AND target=@target AND submitted IS NOT NULL", new { target }, tx) > 0)
            {
                var hits = Store.Read<Hit[]>((string)row.hits);
                var text = string.Join("、", hits.Where(x => x.Notify).Select(x => x.Name + " " + (outcome == 0 ? "平局" : x.Direction == 2 ? "冲突" : outcome == x.Direction ? "正确" : "错误")));
                var title = outcome == 0 ? "平局" : outcome == 1 ? "上涨" : "下跌";
                QueueStore.Enqueue(db, tx, "settle", target, target + Engine.Step + 300000, "BTCUSDT · 结算" + title,
                    $"{Engine.Window(target)} · 永续代理\n{o:0.00} → {c:0.00}\n{text}");
            }
            tx.Commit();
        }
    }
}
