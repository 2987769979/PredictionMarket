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
    private long lastGap;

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
    private bool Decide(MySqlConnection db, long target)
    {
        var sym = Engine.Symbol; var ms = Engine.Step;
        if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM decisions WHERE target=@target AND symbol=@sym AND period_ms=@ms", new { target, sym, ms }) > 0) return true;
        var policy = Policy.Load(db);
        var expires = R2Rules.Expires(target, policy.Ttl);
        var start = target - (long)Engine.Warmup * ms;
        var fut = db.Bars(start, target);
        var active = db.Versions(true);
        // 旧策略仍需 120 根。预热中可以独立记录已具备 21 根的 BTC5-K。
        bool hasK = active.Any(v => v.Rule.Btc5K != null);
        if (hasK && fut.Length < Engine.Warmup && active.Any(v => v.Rule is { R2: null, Btc5K: null }))
            active = active.Where(v => v.Rule.Btc5K != null).ToArray();
        var required = active.Length > 0 && active.All(v => v.Rule.R2 != null || v.Rule.Btc5K != null) ? KRules.Window : Engine.Warmup;
        if (fut.Length < required || fut[^1].T != target - ms || fut[^required].T != target - (long)required * ms)
        {
            // 无完整永续输入时不伪造快照。过期后保留异常审计，继续等待行情回补。
            if (Engine.Now >= expires && lastGap != target)
            {
                lastGap = target;
                if (active.Any(v => v.Rule.R2 != null))
                    db.Log("BTC5-R2", $"{Engine.Window(target)} 数据异常，永续收盘行情不完整");
                if (hasK) db.Log("BTC5-K", $"{Engine.Window(target)} 永续收盘行情不完整");
            }
            return false;
        }
        var spot = db.Bars(start, target, "S").ToDictionary(x => x.T);
        var decision = Engine.Now;
        bool needsSpot = R2Rules.NeedsSpot(active.Select(v => v.Rule));
        if (!spot.ContainsKey(target - ms) && (needsSpot || active.Any(v => v.Rule is { R2: null, Btc5K: null })) &&
            decision - target < Math.Min(policy.MaxAge, policy.Ttl) * 1000 - 600) return false;
        var frame = Engine.Calculate(fut, fut.Length - 1, spot, decision);
        if (frame == null || frame.Target != target || hasK && !frame.Values.ContainsKey("BACK")) return false;
        var hits = new List<Hit>(); var skipped = new List<string>();
        var r2 = R2Rules.Inspect(active, frame);
        foreach (var v in active.Where(v => v.Rule.Btc5K == null))
        {
            var signal = v.Rule.R2 == null ? null : r2!.Signals.Single(s => s.Code == v.Rule.R2.Code);
            var dir = signal == null ? v.Rule.Predict(frame) : signal.Direction;
            if (dir == null) skipped.Add(v.Rule.Name);
            else if (dir != 0) hits.Add(new(v.Sid, v.Id, v.Rev, v.Rule.Name, dir.Value, signal?.Notify ?? v.Notify,
                v.Tested?.Accuracy, v.Tested?.N ?? 0, signal));
        }
        // REST/CSV 回补只恢复计算，重启后由行情重新得到前一期 K。
        bool live = fut[^1].Source == "ws" && !fut.TakeLast(KRules.Window).Any(b => b.Source != "ws" && b.Received >= target);
        var btc5K = KNotice.Inspect(active, frame, hits, live);
        foreach (var s in btc5K?.Signals ?? [])
        {
            var v = active.Single(v => v.Id == s.Version);
            if (s.Direction == null) skipped.Add(v.Rule.Name);
            if (s.Direction is 1 or -1)
                hits.Add(new(v.Sid, v.Id, v.Rev, v.Rule.Name, s.Direction.Value, s.Reason == null,
                    v.Tested?.Accuracy, v.Tested?.N ?? 0, KCode: s.Code));
        }
        using var tx = db.BeginTransaction();
        if (btc5K?.Level == "CONFLICT") db.Log("BTC5-K", $"{Engine.Window(target)} 方向冲突，BTC5-K 仅记录", tx);
        var vote = policy.Decide(hits.ToArray());
        if (r2 != null && vote.Conflict && !vote.Pass && (r2.Main != null || r2.Level == "CONFLICT"))
        {
            r2 = r2 with { Level = "CONFLICT", Direction = 2 };
            db.Log("BTC5-R2", $"{Engine.Window(target)} CONFLICT 方向冲突，停止本期方向提醒", tx);
        }
        if (r2?.Level == "INVALID") db.Log("BTC5-R2", $"{Engine.Window(target)} 数据异常，跳过新策略", tx);
        var offset = long.TryParse(db.Get("clock", tx), out var clock) ? Math.Abs(clock) : long.MaxValue;
        var last = long.TryParse(db.Get("clockAt", tx), out var stamp) ? stamp : 0;
        var midnight = (target + 28800000) / 86400000 * 86400000 - 28800000;
        var reason = r2?.Level == "CONFLICT" ? "CONFLICT · 方向冲突，未推送" :
            hits.Count == 0 ? r2?.Level == "INVALID" ? "数据异常" : "未命中" :
            !vote.Pass && btc5K?.Level == "CONFLICT" ? "BTC5-K 方向冲突，仅记录" :
            !vote.Pass && btc5K?.Level == "REPLAY" && hits.All(h => !h.Notify) ? "补数仅记录" :
            !vote.Pass && btc5K?.Level == "LOG_ONLY" && hits.All(h => !h.Notify) ? "BTC5-K 仅记录" :
            !vote.Pass ? r2?.Level == "LOG_ONLY" && hits.All(h => !h.Notify) ? "S4 仅记录" : "未满足通知条件" :
            policy.Paused ? "已暂停" : decision < target ? "目标尚未开始" :
            decision - target > policy.MaxAge * 1000L ? "行情迟到" : Engine.Now >= expires ? "信号过期" :
            offset > 30000 || decision - last > 180000 ? "时钟未通过校验" :
            policy.Daily > 0 && db.ExecuteScalar<int>("SELECT COUNT(*) FROM outbox WHERE kind='signal' AND target>=@midnight", new { midnight }, tx) >= policy.Daily ? "达到每日上限" :
            db.ExecuteScalar<int>("SELECT COUNT(*) FROM outbox WHERE kind='signal' AND target>@since", new { since = target - policy.Cooldown * 1000L }, tx) > 0 ? "冷却中" : "已入队";
        var direction = vote.Conflict ? "⚠ 涨跌冲突" : "预测" + vote.Direction;
        var names = string.Join("、", hits.Where(x => x.Notify).Select(x => $"{x.Name} v{x.Rev} {(x.Direction == 2 ? "双向" : x.Direction == 1 ? "涨" : "跌")} {x.Accuracy:P1}({x.Samples})"));
        var body = $"{Engine.Window(target)} 北京时间 · 永续代理\n{names}\nR {frame.Values["r"]:0.00}  RSI {frame.Values["rsi"]:0.0}  ATR {frame.Values["atr"]:0.00}%";
        var title = "BTCUSDT · " + direction;
        if (r2?.Main is { } main)
        {
            (title, body) = R2Notice.Compose(frame, hits, main, expires);
            if (reason == "已入队" && !R2Rules.Eligible(r2.Level, target, Engine.Now, expires, policy.Paused)) reason = "信号过期";
        }
        if (hits.Any(h => h.Notify && h.KCode != null) && hits.All(h => !h.Notify || h.KCode != null))
        {
            var codes = hits.Where(h => h.Notify).Select(h => h.KCode == "FIRST_K" ? "K1 首次触发" : h.KCode);
            body = $"{Engine.Window(target)} 北京时间 · BTCUSDT 永续\n{string.Join("、", codes)}";
        }
        if (hits.Any(h => h.Notify && h.KCode is "FIRST_K" or "K"))
            body += "\n" + KNotice.Explanation(frame);
        var send = reason == "已入队" && QueueStore.Enqueue(db, tx, "signal", target, expires, title, body);
        if (!send && reason == "已入队") reason = "所有通知方式已关闭";
        // 将实际参与此窗口的版本写入快照，便于日后区分未启用、未命中和缺指标。
        var snapshot = Store.Pack(new { frame, skipped, r2, btc5K, activeVersions = active.Select(v => v.Id).ToArray(),
            version = 1, received = fut[^1].Received });
        try
        {
            db.Execute("INSERT INTO decisions(symbol,period_ms,target,decided,snapshot,hits,reason,body,notified) VALUES(@sym,@ms,@target,@decision,@snapshot,@json,@reason,@body,@send)",
                new { sym, ms, target, decision, snapshot, json = Store.Pack(hits), reason, body, send }, tx);
        }
        catch (MySqlException e) when (e.Number == 1062)
        {
            // 另一执行器已提交完整决策，本次连同通知记录一起回滚。
            tx.Rollback();
            return true;
        }
        foreach (var hit in hits.Where(h => h.KCode == null)) db.Execute("INSERT INTO signals(version_id,symbol,period_ms,target,direction) VALUES(@vid,@sym,@ms,@target,@dir)",
            new { vid = hit.Version, sym, ms, target, dir = hit.Direction }, tx);
        foreach (var s in btc5K?.Signals ?? [])
            db.Execute("INSERT INTO signals(version_id,symbol,period_ms,target,direction,skip_reason) VALUES(@version,@sym,@ms,@target,@direction,@skip)",
                new { s.Version, sym, ms, target, s.Direction, skip = s.Reason ?? (send ? null : reason) }, tx);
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
                var sent = hits.Where(x => x.Notify).ToArray();
                var text = string.Join("、", sent.Select(x => x.Name + " " + (x.Direction == 2 ? "冲突" :
                    outcome == 0 && x.KCode != null ? "平盘（不计）" : outcome == x.Direction ? "正确" : "错误")));
                var title = outcome == 0 ? sent.Any(x => x.KCode != null) ? "平盘" : "平盘（判输）" : outcome == 1 ? "上涨" : "下跌";
                var prefix = hits.Any(h => h.R2?.Delivery == "HIGH" && h.Notify) ? "【重点提醒】" :
                    hits.Any(h => h.R2?.Delivery == "NORMAL" && h.Notify) ? "【普通提醒】" : "";
                QueueStore.Enqueue(db, tx, "settle", target, target + Engine.Step + 300000, prefix + "BTCUSDT · 结算" + title,
                    $"{Engine.Window(target)} · 永续代理\n{o:0.00} → {c:0.00}\n{text}");
            }
            tx.Commit();
        }
    }
}
