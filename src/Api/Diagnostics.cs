using Dapper;
using SignalLab;

/// <summary>按预测窗口查询策略诊断。过滤器只影响历史列表，区间图表始终显示完整统计。</summary>
sealed class DiagnosisQuery
{
    public int Version { get; init; }
    public long Start { get; init; }
    public long End { get; init; }
    public long? Target { get; init; }
    public bool? ActiveOnly { get; init; }
    public string? Status { get; init; }
    public string? Blocker { get; init; }
    public int? Page { get; init; }
    public int? Size { get; init; }
}

/// <summary>仅读取决策时已冻结的指标，不从后来补齐的行情推断实时结果，不调用通知队列。</summary>
static class Diagnostics
{
    private sealed record Snapshot(Frame Frame, int[]? ActiveVersions, R2Window? R2);
    private sealed record Window(long Target, string Regime, int? Direction, int? Recorded, bool? Active,
        string Source, int Up, int Down, string[] Blockers, string Reason, int? Outcome);

    /// <summary>叶子未满足次数可重叠。单项阻断只计算本方向能够由这一项独立补齐的窗口。</summary>
    private sealed class Counts
    {
        public int Failed { get; private set; }
        public int Missing { get; private set; }
        public int Blocked { get; private set; }
        /// <summary>缺数据、未满足分别累计，仅有决定作用的失败也计入单项阻断。</summary>
        public void Add(bool? pass, bool blocks)
        {
            if (pass == false) Failed++;
            if (pass == null) Missing++;
            if (blocks) Blocked++;
        }
    }

    /// <summary>在同一个只读快照中流式扫描决策。仅保留命中筛选的轻量行和当前选中窗口的条件树。</summary>
    public static object Read([AsParameters] DiagnosisQuery q)
    {
        new QueryRange(q.Start, q.End).Check();
        if (q.End - q.Start > 366L * 86400000 || q.Size is < 1 or > 100 || q.Page is < 1 ||
            q.Status is not (null or "" or "hit" or "miss" or "missing" or "near" or "replay" or "recorded"))
            throw new ArgumentException("请检查日期、筛选或分页，每次最多查询 366 天");
        using var db = Store.Open();
        using var tx = db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var versions = db.Versions(tx: tx);
        var ver = versions.SingleOrDefault(v => v.Id == q.Version) ?? throw new ArgumentException("策略版本不存在");
        var logs = db.Query("SELECT ts,detail FROM logs WHERE category='发布' ORDER BY ts,id", transaction: tx);
        var history = new ActivationHistory(versions, ver.Sid, logs.Select(l => ((long)l.ts, (string)l.detail)));
        var rows = new List<Window>();
        var counts = new Dictionary<string, Counts>();
        var labels = new Dictionary<string, object>();
        object? focus = null;
        int available = 0, total = 0, hits = 0, missing = 0, near = 0, recorded = 0, inferred = 0;
        int size = q.Size ?? 10, page = q.Page ?? 1;
        long first = (page - 1L) * size;
        var data = db.Query("""
            SELECT d.target,d.decided,d.snapshot,d.reason,d.outcome,s.direction
            FROM decisions d LEFT JOIN signals s ON s.version_id=@version AND s.symbol=d.symbol
                AND s.period_ms=d.period_ms AND s.target=d.target AND s.direction<>0
            WHERE d.symbol=@symbol AND d.period_ms=@step AND d.target>=@start AND d.target<@end
            ORDER BY d.target DESC
            """, new { q.Version, q.Start, q.End, symbol = Engine.Symbol, step = Engine.Step }, tx, buffered: false);
        foreach (var d in data)
        {
            available++;
            var snap = Store.Read<Snapshot>((string)d.snapshot);
            var frame = snap.Frame;
            int? actual = (int?)d.direction;
            var (active, source) = history.Resolve(ver.Id, (long)d.decided, snap.ActiveVersions, actual != null);
            if (q.ActiveOnly == true && active != true) continue;
            if (source == "log") inferred++;
            var result = Diagnosis.Inspect(ver.Rule, frame, active == true && snap.R2?.RequiresSpot == true);
            total++;
            if (actual != null) recorded++;
            if (result.Direction == null) missing++;
            bool hit = result.Direction is not (0 or null);
            if (hit) hits++;
            var blocks = new List<string>();
            void Add(string id, bool? pass, bool blocked)
            {
                if (!counts.TryGetValue(id, out var count)) counts[id] = count = new();
                count.Add(pass, blocked);
                if (blocked) blocks.Add(id);
            }
            if (ver.Rule.Regime != "全部") Add("regime", result.RegimePassed, result.RegimeBlocks);
            foreach (var c in result.Up.Checks.Concat(result.Down.Checks))
            {
                if (c.IsGroup) continue;
                Add(c.Path, c.Passed, c.Blocks);
                if (total == 1) labels[c.Path] = new { c.Key, c.Op, c.Value, c.Upper };
            }
            if (blocks.Count > 0) near++;
            bool matches = q.Status switch
            {
                "hit" => hit, "miss" => result.Direction == 0, "missing" => result.Direction == null,
                "near" => blocks.Count > 0, "recorded" => actual != null, "replay" => active != true, _ => true
            };
            if (!matches || (!string.IsNullOrEmpty(q.Blocker) && !blocks.Contains(q.Blocker))) continue;
            var row = new Window((long)d.target, frame.Regime, result.Direction, actual, active, source,
                result.Up.Matched, result.Down.Matched, blocks.ToArray(), (string)d.reason, (int?)d.outcome);
            if (rows.Count == first || row.Target == q.Target)
            {
                if (row.Target == q.Target) page = rows.Count / size + 1;
                if (row.Target == q.Target || focus == null) focus = new { row, result };
            }
            rows.Add(row);
        }
        tx.Commit();
        page = Math.Min(page, Math.Max(1, (rows.Count + size - 1) / size));
        // 自动刷新时最后一页可能已消失，前端在修正页码后再取新的首行。
        return new
        {
            total, available, hits, recorded, missing, near, inferred, counts, labels, focus,
            page, size, matched = rows.Count, rows = rows.Skip((page - 1) * size).Take(size)
        };
    }
}
