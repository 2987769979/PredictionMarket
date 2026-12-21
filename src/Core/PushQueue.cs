using Dapper;
using MySqlConnector;
using System.Security.Cryptography;
using System.Text;

namespace SignalLab;

/// <summary>持久化微信频控、逐次请求和平台回执，所有时间均为毫秒时间戳。</summary>
public static class PushQueue
{
    /// <summary>重启后回收中断的租约。限流等待不增加发送次数，超过时效的任务直接结束。</summary>
    internal static bool Reserve(MySqlConnection db, MySqlTransaction tx, DesktopMessage item, PushOptions options, long now)
    {
        var id = item.Id;
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PushPlusClient.Content(item))));
        if (item.Attempt > 1)
        {
            db.Execute("""
                UPDATE push_attempt SET state='unknown',detail='上次请求中断，受理状态未知'
                WHERE message_id=@id AND state='leased'
                """, new { id }, tx);
            var last = db.ExecuteScalar<string>("SELECT state FROM push_attempt WHERE message_id=@id ORDER BY attempt DESC LIMIT 1", new { id }, tx);
            if (!options.AutoRetry || item.Attempt > options.Timing(item.Kind).Delays.Length + 1 ||
                (last == "unknown" && !options.RetryUnknown))
            {
                Stop(db, tx, id, now, "重试已关闭或达到上限");
                return false;
            }
        }

        // 已确认连不上服务的请求不占相同内容配额。超时可能已被受理，保守计入。
        var same = db.ExecuteScalar<long?>("""
            SELECT started FROM push_attempt WHERE fingerprint=@fingerprint AND started>@start
            ORDER BY started DESC LIMIT 1 OFFSET 2
            """, new { fingerprint, start = now - 3600000 }, tx);
        long next = same + 3600000 ?? 0;
        string reason = "相同内容每小时最多 3 次";
        if (options.RateLimit)
        {
            var minute = db.ExecuteScalar<long?>("""
                SELECT started FROM push_attempt WHERE started>@start ORDER BY started DESC LIMIT 1 OFFSET 4
                """, new { start = now - 60000 }, tx);
            if (minute is long first && first + 60000 > next)
            {
                next = first + 60000;
                reason = "每分钟最多 5 次";
            }
            long day = (now + 28800000) / 86400000 * 86400000 - 28800000;
            if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM push_attempt WHERE started>=@day", new { day }, tx) >= options.DailyLimit)
            {
                next = Math.Max(next, day + 86400000);
                reason = "达到微信每日请求上限";
            }
        }
        if (next > now)
        {
            if (next >= item.Expires) Stop(db, tx, id, now, reason + "，有效期内无法再发");
            else db.Execute("""
                UPDATE desktop_delivery SET status='queued',result=@reason,next_at=@next,updated=@now,lease_until=0
                WHERE message_id=@id AND channel='pushplus'
                """, new { id, now, next, reason }, tx);
            return false;
        }
        db.Execute("""
            INSERT INTO push_attempt(message_id,attempt,started,route,fingerprint)
            VALUES(@id,@attempt,@now,@network,@fingerprint)
            """, new { id, item.Attempt, now, options.Network, fingerprint }, tx);
        return true;
    }

    /// <summary>终止未发送的任务时保留此前可能已送达的事实。</summary>
    private static void Stop(MySqlConnection db, MySqlTransaction tx, long id, long now, string reason)
    {
        string status = HadUnknown(db, tx, id) ? "unknown" : "skipped";
        db.Execute("""
            UPDATE desktop_delivery SET status=@status,result=@reason,updated=@now,next_at=0,lease_until=0
            WHERE message_id=@id AND channel='pushplus'
            """, new { id, now, reason, status }, tx);
        QueueStore.Summarize(db, tx, id);
    }

    /// <summary>先前一次响应丢失时，后续失败无法证明整条消息未送达。</summary>
    internal static bool HadUnknown(MySqlConnection db, MySqlTransaction tx, long id) =>
        db.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM push_attempt WHERE message_id=@id AND state='unknown')", new { id }, tx);

    /// <summary>与通道状态同时提交。被取消的在途请求只记录结果，不能复活队列或启动新账号的查询。</summary>
    internal static void Record(MySqlConnection db, MySqlTransaction tx, DesktopMessage item, PushResult result,
        int elapsed, long now, long? retry, bool active, bool track)
    {
        var id = item.Id;
        db.Execute("""
            UPDATE push_attempt SET state=@status,detail=@detail,elapsed=@elapsed,retry_at=@next,
                fingerprint=IF(@unsent,NULL,fingerprint)
            WHERE message_id=@id AND attempt=@attempt
            """, new { id, item.Attempt, result.Status, result.Detail, elapsed, next = active ? retry : null,
                unsent = result.Unsent || result.Status is "expired" or "skipped" }, tx);
        if (!active || result.Status != "submitted") return;
        bool query = track && result.ShortCode != null;
        db.Execute("""
            INSERT INTO push_receipt(message_id,short_code,accepted,next_check,detail)
            VALUES(@id,@code,@now,@next,@detail)
            """, new { id, code = result.ShortCode ?? "", now, next = query ? now + 3000 : (long?)null,
                detail = result.ShortCode == null ? "未返回可查询的流水号" : query ? "等待查询投递结果" : "未开启投递查询" }, tx);
    }

    /// <summary>读取新旧版本投递记录。只返回脱敏流水号、公开错误和时间信息。</summary>
    public static object History(long id)
    {
        using var db = Store.Open();
        var attempts = db.Query("""
            SELECT attempt,started,route,state,detail,elapsed,retry_at FROM push_attempt
            WHERE message_id=@id ORDER BY attempt
            """, new { id }).ToList();
        if (attempts.Count == 0)
            attempts = db.Query("""
                SELECT ROW_NUMBER() OVER(ORDER BY id) attempt,ts-elapsed started,elapsed,SUBSTRING(result,10) detail
                FROM delivery_log WHERE message_id=@id AND result LIKE 'pushplus %' ORDER BY id
                """, new { id }).ToList();
        var receipt = db.QueryFirstOrDefault("""
            SELECT accepted,state,detail,checks,next_check,
            IF(short_code='',NULL,CONCAT(LEFT(short_code,4),'…',RIGHT(short_code,4))) code
            FROM push_receipt WHERE message_id=@id
            """, new { id });
        var checks = db.Query("""
            SELECT ts,elapsed,SUBSTRING(result,9) detail FROM delivery_log
            WHERE message_id=@id AND result LIKE 'receipt %' ORDER BY id
            """, new { id });
        return new { attempts, receipt, checks };
    }
}
