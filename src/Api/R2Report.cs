using Dapper;
using SignalLab;

/// <summary>等级按当时的订阅互斥统计。策略总览另按当前启用版本的命中集合去重。</summary>
static class R2Report
{
    /// <summary>一条方向消息可有多个投递通道。先以消息为单位聚合，微信只有成功回执才计为确认送达。</summary>
    public static object Read(long? start, long? end)
    {
        new QueryRange(start, end).Check();
        using var db = Store.Open();
        using var tx = db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var args = new { start, end, symbol = Engine.Symbol, step = Engine.Step };
        var levels = db.Query("""
            WITH windows AS (
                SELECT d.target, d.outcome, d.snapshot->>'$.r2.level' tier,
                       d.snapshot->>'$.r2.direction' direction
                FROM decisions d
                WHERE d.symbol=@symbol AND d.period_ms=@step AND (@start IS NULL OR d.target>=@start)
                  AND (@end IS NULL OR d.target<@end) AND d.snapshot->>'$.r2.level' IS NOT NULL
            )
            SELECT w.tier levelCode, COUNT(*) total,
                SUM(IF(w.outcome<>0 AND w.direction=w.outcome,1,0)) wins,
                SUM(IF(w.outcome<>0 AND w.direction=-w.outcome,1,0)) losses,
                SUM(IF(w.outcome=0,1,0)) ties, SUM(w.outcome IS NULL) pending,
                COUNT(o.id) queued, COUNT(n.message_id) nativeCount, SUM(IF(n.status='submitted',1,0)) nativeSubmitted,
                COUNT(f.message_id) floatingCount, SUM(IF(f.status='submitted',1,0)) shown,
                COUNT(p.message_id) wechatCount, SUM(IF(c.state='delivered',1,0)) delivered
            FROM windows w
            LEFT JOIN outbox o ON w.tier IN ('HIGH','NORMAL') AND o.target=w.target AND o.kind='signal'
            LEFT JOIN desktop_delivery n ON n.message_id=o.id AND n.channel='native'
            LEFT JOIN desktop_delivery f ON f.message_id=o.id AND f.channel='floating'
            LEFT JOIN desktop_delivery p ON p.message_id=o.id AND p.channel='pushplus'
            LEFT JOIN push_receipt c ON c.message_id=o.id
            WHERE w.tier IN ('HIGH','NORMAL','LOG_ONLY','MUTED','CONFLICT','INVALID')
            GROUP BY w.tier
            """, args, tx).ToArray();

        // 最多三条嵌套策略，返回每种命中集合的计数，页面筛选任何子集时都只加一次。
        var cohorts = db.Query("""
            WITH matched AS (
              SELECT s.target, GROUP_CONCAT(s.version_id ORDER BY s.version_id) ids,
                     CASE WHEN MAX(s.direction)=2 OR MIN(s.direction)<>MAX(s.direction) THEN 'conflict'
                          WHEN MAX(d.outcome) IS NULL THEN 'pending' WHEN MAX(d.outcome)=0 THEN 'tie'
                          WHEN MAX(s.direction)=MAX(d.outcome) THEN 'win' ELSE 'loss' END verdict
              FROM signals s JOIN decisions d USING (symbol,period_ms,target)
              JOIN versions v ON v.id=s.version_id JOIN strategies a ON a.id=v.sid AND a.active_id=v.id
              WHERE v.definition->>'$.r2.ruleSet'='BTC5-R2' AND s.symbol=@symbol AND s.period_ms=@step
                AND (@start IS NULL OR s.target>=@start) AND (@end IS NULL OR s.target<@end)
              GROUP BY s.target
            )
            SELECT ids,COUNT(*) total,SUM(verdict='win') wins,SUM(verdict='loss') losses,
                SUM(verdict='pending') pending,SUM(verdict='tie') ties,SUM(verdict='conflict') conflicts
            FROM matched GROUP BY ids
            """, args, tx).ToArray();
        tx.Commit();
        return new { levels, cohorts };
    }
}
