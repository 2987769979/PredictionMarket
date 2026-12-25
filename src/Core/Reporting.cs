using Dapper;
using MySqlConnector;

namespace SignalLab;

/// <summary>按启用版本汇总实盘采集到的信号。没有可判定样本时比率为空。</summary>
public sealed class StrategyStats
{
    public int VersionId { get; init; }
    public string Name { get; init; } = "";
    public int Rev { get; init; }
    public long Wins { get; init; }
    public long Losses { get; init; }
    public long Pending { get; init; }
    public long Ties { get; init; }
    public long Conflicts { get; init; }
    public long N => Wins + Losses;
    public long Total => N + Pending + Conflicts + Ties;
    public decimal? Accuracy => N > 0 ? (decimal)Wins / N : null;
    public decimal? ErrorRate => N > 0 ? (decimal)Losses / N : null;
}

/// <summary>查询条件共用的时间边界，起始时刻包含，结束时刻不包含。</summary>
public readonly record struct QueryRange(long? Start, long? End)
{
    /// <summary>统一检查时间范围，允许仅指定一端。</summary>
    public void Check()
    {
        if (Start < 0 || End < 0 || Start >= End) throw new ArgumentException("开始日期不能晚于结束日期");
    }
}

/// <summary>报表和窗口查询共用同一分类顺序，确保明细能逐条核对。</summary>
public static class Reporting
{
    // 仅 BTC5-K 将目标平盘单列，不能回写其他策略的历史判定。
    public const string Outcome = """
        CASE WHEN d.outcome IS NULL THEN 'pending'
             WHEN s.direction = 2 THEN 'conflict'
             WHEN d.outcome = 0 AND v.definition->>'$.btc5K.ruleSet' = 'BTC5-K' THEN 'tie'
             WHEN s.direction = d.outcome THEN 'win'
             ELSE 'loss' END
        """;

    /// <summary>按预测窗口而非通知时间筛选。当前启用版允许零命中，历史概览只显示实际命中过的版本。</summary>
    public static StrategyStats[] Read(MySqlConnection db, QueryRange range, bool active)
    {
        range.Check();
        return db.Query<StrategyStats>($"""
            WITH classified AS (
                SELECT s.version_id, {Outcome} AS verdict
                FROM signals s JOIN decisions d USING(symbol,period_ms,target) JOIN versions v ON v.id=s.version_id
                WHERE s.symbol=@symbol AND s.period_ms=@step AND s.direction<>0
                  AND (@start IS NULL OR s.target>=@start) AND (@end IS NULL OR s.target<@end)
            ), counts AS (
                SELECT version_id, SUM(verdict='pending') pending, SUM(verdict='tie') ties,
                       SUM(verdict='conflict') conflicts, SUM(verdict='win') wins, SUM(verdict='loss') losses
                FROM classified GROUP BY version_id
            )
            SELECT v.id VersionId,v.rev,v.definition->>'$.name' AS Name,
                   COALESCE(c.wins,0) Wins,COALESCE(c.losses,0) Losses,COALESCE(c.ties,0) Ties,
                   COALESCE(c.pending,0) Pending,COALESCE(c.conflicts,0) Conflicts
            FROM strategies a JOIN versions v ON v.sid=a.id
            LEFT JOIN counts c ON c.version_id=v.id
            WHERE IF(@active,a.active_id=v.id,c.version_id IS NOT NULL)
            ORDER BY v.sid, v.rev DESC
            """, new { range.Start, range.End, active, symbol = Engine.Symbol, step = Engine.Step }).ToArray();
    }
}
