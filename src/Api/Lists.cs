using Dapper;
using SignalLab;

/// <summary>通用列表请求。新页面传 size 后页码从 1 开始，旧控制台保持原有数组约定。</summary>
sealed class ListQuery
{
    public int? Page { get; init; }
    public int? Size { get; init; }
    public long? Start { get; init; }
    public long? End { get; init; }
    public string? Q { get; init; }
    public string? Status { get; init; }
    public string? Kind { get; init; }
    public int? Version { get; init; }
    public long? Id { get; init; }
}

/// <summary>各查询只拼接代码内的 SQL 片段；关键字、时间、分类与分页参数全部绑定。</summary>
static class Lists
{
    /// <summary>回测记录可按任务编号、策略名、回测类型和进度筛选。</summary>
    public static object Runs([AsParameters] ListQuery query) => Read(query,
        "r.id,r.created,r.status,r.progress,r.error_msg,r.request_json,r.data_hash",
        "runs r", "r.created", "r.id", """
        (@id IS NULL OR r.id=@id) AND (@status='' OR r.status=@status)
        AND (@kind='' OR IF(JSON_LENGTH(r.request_json,'$.axes')>0,'search','backtest')=@kind)
        AND (@q='' OR LOCATE(@q,CONCAT('#',r.id))>0 OR LOCATE(@q,r.error_msg)>0 OR EXISTS(
            SELECT 1 FROM versions v WHERE JSON_CONTAINS(r.request_json,CAST(v.id AS JSON),'$.ids')
            AND LOCATE(LOWER(@q),LOWER(v.definition->>'$.name'))>0))
        """);

    /// <summary>按窗口分页。同一窗口多个策略命中只返回一次，版本和对错条件约束同一条命中。</summary>
    public static object Signals([AsParameters] ListQuery query) => Read(query,
        "d.*", "decisions d", "d.target", "d.target", $"""
        d.symbol=@symbol AND d.period_ms=@step AND
        EXISTS(SELECT 1 FROM signals s JOIN versions v ON v.id=s.version_id
            WHERE s.symbol=d.symbol AND s.period_ms=d.period_ms AND s.target=d.target
            AND (@version IS NULL OR s.version_id=@version)
            AND (@status='' OR ({Reporting.Outcome})=@status)
            AND (@q='' OR LOCATE(@q,d.reason)>0 OR LOCATE(LOWER(@q),LOWER(v.definition->>'$.name'))>0))
        """, 50);

    /// <summary>按业务消息分页，支持系统通知、悬浮窗和微信的独立投递结果。</summary>
    public static object Messages([AsParameters] ListQuery query) => Read(query, """
        o.*,n.status native_status,n.result native_result,n.attempts native_attempts,
        f.status floating_status,f.result floating_result,f.attempts floating_attempts,
        p.status pushplus_status,p.result pushplus_result,p.attempts pushplus_attempts,
        CASE WHEN n.channel IS NULL AND f.channel IS NULL AND p.channel IS NULL THEN
        (SELECT result FROM delivery_log WHERE message_id=o.id ORDER BY id DESC LIMIT 1) END AS result
        """, """
        outbox o
        LEFT JOIN desktop_delivery n ON n.message_id=o.id AND n.channel='native'
        LEFT JOIN desktop_delivery f ON f.message_id=o.id AND f.channel='floating'
        LEFT JOIN desktop_delivery p ON p.message_id=o.id AND p.channel='pushplus'
        """, "o.created", "o.id", """
        (@id IS NULL OR o.id=@id) AND (@kind='' OR o.kind=@kind)
        AND (@status='' OR o.status=@status OR n.status=@status OR f.status=@status OR p.status=@status)
        AND (@q='' OR LOCATE(LOWER(@q),LOWER(CONCAT_WS(' ',o.title,o.body,n.result,f.result,p.result,
          IF(p.channel IS NOT NULL,'微信 PushPlus',NULL))))>0)
        """);

    /// <summary>读取符合当前分类、事件文本和北京时间范围的日志。</summary>
    public static object Logs([AsParameters] ListQuery query) => Read(query, "l.*", "logs l", "l.ts", "l.id", """
        (@kind='' OR l.category=@kind)
        AND (@q='' OR LOCATE(LOWER(@q),LOWER(CONCAT_WS(' ',l.category,l.detail)))>0)
        """);

    /// <summary>在同一个数据库快照中计数、修正越界页、读取明细，避免刷新时总数和内容错位。</summary>
    private static object Read(ListQuery input, string fields, string source, string time, string key, string where, int legacySize = 200)
    {
        new QueryRange(input.Start, input.End).Check();
        var q = input.Q?.Trim() ?? "";
        if (q.Length > 120 || input.Size is < 1 or > 100 || input.Page < 0)
            throw new ArgumentException("请检查关键词长度、页码和每页条数");
        var size = input.Size ?? legacySize;
        var args = new DynamicParameters(new
        {
            input.Start,
            input.End,
            input.Id,
            input.Version,
            q,
            size,
            status = input.Status ?? "",
            kind = input.Kind ?? "",
            symbol = Engine.Symbol,
            step = Engine.Step
        });
        var filter = $" FROM {source} WHERE ({where}) AND (@start IS NULL OR {time}>=@start) AND (@end IS NULL OR {time}<@end)";
        using var db = Store.Open();
        using var tx = db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        // 明细直达链接和旧版列表不额外统计总数。
        var total = input.Size.HasValue ? db.ExecuteScalar<long>("SELECT COUNT(*)" + filter, args, tx) : 0;
        var page = input.Size.HasValue
            ? Math.Clamp((long)(input.Page ?? 1), 1, Math.Max(1, (total + size - 1) / size))
            : 1L + (input.Page ?? 0);
        args.Add("skip", (page - 1) * size);
        var rows = db.Query($"SELECT {fields}{filter} ORDER BY {key} DESC LIMIT @size OFFSET @skip", args, tx).ToArray();
        tx.Commit();
        if (!input.Size.HasValue) return rows;
        return new { rows, total, page, size };
    }

    /// <summary>分类按库中实际出现的值生成，不遗漏新增日志来源。</summary>
    public static string[] Categories()
    {
        using var db = Store.Open();
        return db.Query<string>("SELECT DISTINCT category FROM logs ORDER BY category").ToArray();
    }
}
