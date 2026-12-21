using Dapper;
using MySqlConnector;

namespace SignalLab;

/// <summary>展示设置单独存储，切换通道不会覆盖策略、暂停状态和每日限额。</summary>
public sealed record DesktopSettings(bool Native = true, bool Floating = true, int HistoryHours = 24,
    int FloatSeconds = 30, bool TopMost = true, bool Sound = true, bool Countdown = true)
{
    /// <summary>保存前检查范围，0 秒代表只允许手动关闭。</summary>
    public void Check()
    {
        if (HistoryHours is < 1 or > 168 || FloatSeconds is not (0 or 5 or 10 or 30 or 60 or 300))
            throw new ArgumentException("通知保留时间为 1 到 168 小时，悬浮窗可选 5、10、30、60、300 秒或手动关闭");
    }

    /// <summary>只允许预定义的两种本地投递方式。</summary>
    public bool Enabled(string channel) => channel switch { "native" => Native, "floating" => Floating, _ => false };

    /// <summary>测试可指定单通道，正式通知取入队时所有开启的通道。</summary>
    public string[] Targets(string? requested = null)
    {
        if (requested is not (null or "native" or "floating")) throw new ArgumentException("未知通知方式");
        return new[] { "native", "floating" }.Where(c => Enabled(c) && (requested == null || requested == c)).ToArray();
    }

    /// <summary>首次升级使用双通道默认值，保留旧的策略通知配置。</summary>
    public static DesktopSettings Load(MySqlConnection db, MySqlTransaction? tx = null) =>
        db.Get("desktop", tx) is string json ? Store.Read<DesktopSettings>(json) : new();
}

/// <summary>发件箱中的单通道租约。Id 对应唯一的业务消息。</summary>
public sealed class DesktopMessage
{
    public long Id { get; init; }
    public long Target { get; init; }
    public long Expires { get; init; }
    public string Kind { get; init; } = "";
    public string Channel { get; init; } = "";
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public int Attempt { get; init; }
    public bool AlreadySounded { get; init; }
    public string DetailsUrl => $"http://127.0.0.1:{(Store.Validation ? 5289 : 5288)}/#message/{Id}";

    /// <summary>重新读取开关，避免关闭、暂停或过期后才从队列里弹出。</summary>
    public bool Allowed(DesktopSettings options, Policy policy) => options.Enabled(Channel) && Permitted(policy);

    /// <summary>微信和桌面共用业务资格，暂停方向时结算和独立测试仍可投递。</summary>
    public bool Permitted(Policy policy) => Kind switch
    {
        "signal" => !policy.Paused,
        "settle" => policy.Settle,
        "health" => policy.Alerts,
        "test" => true,
        _ => false
    };
}

/// <summary>一个业务事件对应一条消息，每个通道独立领取、去重、退避和完成。</summary>
public static class QueueStore
{
    /// <summary>可加入决策事务。重复业务键直接返回，避免重启或切换开关后重复提醒。</summary>
    public static bool Enqueue(MySqlConnection db, MySqlTransaction? tx, string kind, long target, long expires, string title, string body, string? channel = null)
    {
        using var own = tx == null ? db.BeginTransaction() : null;
        tx ??= own!;
        var selected = Targets(DesktopSettings.Load(db, tx), PushPlusSettings.Load(db, tx), kind, channel);
        if (selected.Length == 0) return false;
        var key = $"{kind}:{Engine.Symbol}:{Engine.Step}:{target}";
        var now = Engine.Now;
        if (kind == "signal" && (now < target || now >= expires)) return false;
        long id;
        try
        {
            id = db.ExecuteScalar<long>("""
                INSERT INTO outbox(event_key,kind,target,created,expires,title,body)
                VALUES(@key,@kind,@target,@now,@expires,@title,@body);
                SELECT LAST_INSERT_ID()
                """, new { key, kind, target, now, expires, title, body }, tx);
        }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
        db.Execute("INSERT INTO desktop_delivery(message_id,channel,updated) VALUES(@id,@c,@now)",
            selected.Select(c => new { id, c, now }), tx);
        own?.Commit();
        return true;
    }

    /// <summary>正式消息按独立开关分发，桌面测试不向外部发送，微信测试必须明确指定。</summary>
    public static string[] Targets(DesktopSettings desktop, PushPlusSettings push, string kind, string? channel = null)
    {
        if (channel == PushPlusSettings.Channel)
            return push.Accepts(kind) ? [PushPlusSettings.Channel] : [];
        var local = desktop.Targets(channel);
        return kind != "test" && channel == null && push.Accepts(kind) ? [.. local, PushPlusSettings.Channel] : local;
    }

    /// <summary>托盘和微信后台各领自己的任务。只有已成功的桌面提示才会抑制第二次本机响铃。</summary>
    public static DesktopMessage? Claim(MySqlConnection db, PushPlusSettings? push = null)
    {
        bool pushPlus = push != null;
        long now = Engine.Now;
        using var tx = db.BeginTransaction();
        // 同一实例共用频率预算，先锁微信设置行，再核对消息租约，避免切换账号时领取旧消息。
        if (push != null)
        {
            var current = PushPlusSettings.Load(db, tx, editing: true);
            if (current.Cipher != push.Cipher || current.Enabled != push.Enabled ||
                Store.Pack(current.Options) != Store.Pack(push.Options)) return null;
        }
        var item = db.QueryFirstOrDefault<DesktopMessage>("""
            SELECT o.id,o.kind,o.target,o.expires,o.title,o.body,d.channel,d.attempts+1 AS Attempt,
                   EXISTS(SELECT 1 FROM desktop_delivery sound WHERE sound.message_id=o.id
                     AND sound.channel IN ('native','floating') AND sound.status='submitted') AS AlreadySounded
            FROM desktop_delivery d JOIN outbox o ON o.id=d.message_id
            WHERE o.status='queued' AND o.expires>@now AND d.next_at<=@now
            AND (o.kind<>'signal' OR o.target<=@now)
            AND IF(@pushPlus, d.channel='pushplus', d.channel IN ('native','floating'))
            AND (d.status='queued' OR (d.status='leased' AND d.lease_until<=@now))
            ORDER BY o.kind='signal' DESC,o.id,d.channel='native' DESC LIMIT 1 FOR UPDATE SKIP LOCKED
            """, new { now, pushPlus }, tx);
        if (item != null && push != null && !PushQueue.Reserve(db, tx, item, push.Options, now))
            item = null;
        if (item != null)
            db.Execute("""
                UPDATE desktop_delivery SET status='leased',attempts=@attempt,updated=@now,lease_until=@lease
                WHERE message_id=@id AND channel=@channel
                """, new { item.Id, item.Channel, item.Attempt, now,
                    lease = now + (push == null ? 15000 : 5000 + push.Options.Timing(item.Kind).Timeout * 1000) }, tx);
        tx.Commit();
        return item;
    }

    /// <summary>桌面失败沿用原有指数退避，不读取微信重试参数。</summary>
    public static void Complete(MySqlConnection db, DesktopMessage item, string status, string result, int elapsed, int retries)
    {
        var now = Engine.Now;
        long? retry = status == "failed" && item.Attempt <= retries ? now + (1000L << Math.Min(item.Attempt - 1, 8)) : null;
        Finish(db, item, status, result, elapsed, now, retry);
    }

    /// <summary>微信按消息种类独立计算下次投递时间，不改变其他通道。</summary>
    public static void CompletePush(MySqlConnection db, DesktopMessage item, PushResult push, int elapsed, PushOptions options)
    {
        if (item.Channel != PushPlusSettings.Channel) throw new ArgumentException("当前任务不属于微信通道");
        var now = Engine.Now;
        Finish(db, item, push.Status, push.Detail, elapsed, now, options.RetryAt(item, push, now), push, options.Track);
    }

    /// <summary>单通道失败时只重试当前任务，成功通道不可重复领取。</summary>
    private static void Finish(MySqlConnection db, DesktopMessage item, string status, string result, int elapsed,
        long now, long? retry, PushResult? push = null, bool track = false)
    {
        if (retry < item.Expires) status = "queued";
        else retry = null;
        using var tx = db.BeginTransaction();
        // 两个独立进程可同时完成同一消息，先锁定父行，再更新通道和汇总状态。
        db.ExecuteScalar<long>("SELECT id FROM outbox WHERE id=@id FOR UPDATE", new { item.Id }, tx);
        if (push != null && status == "failed" && PushQueue.HadUnknown(db, tx, item.Id))
        {
            status = "unknown";
            result = "此前受理状态未知，最后一次：" + result;
        }
        if (result.Length > 140) result = result[..140];
        var changed = db.Execute("""
            UPDATE desktop_delivery SET status=@status,result=@result,updated=@now,next_at=@retry,lease_until=0
            WHERE message_id=@id AND channel=@channel AND status='leased' AND attempts=@attempt
            """, new { item.Id, item.Channel, item.Attempt, status, result, now, retry = retry ?? 0 }, tx);
        if (push != null)
            PushQueue.Record(db, tx, item, push, elapsed, now, retry, changed == 1, track);
        if (changed == 1)
        {
            db.Execute("""
                INSERT INTO delivery_log(message_id,ts,result,elapsed) VALUES(@id,@now,@detail,@elapsed);
                UPDATE outbox SET attempts=GREATEST(attempts,@attempt),
                  submitted=IF(@status='submitted',COALESCE(submitted,@now),submitted) WHERE id=@id
                """, new { item.Id, now, detail = item.Channel + " " + result, elapsed, item.Attempt, status }, tx);
            Summarize(db, tx, item.Id);
        }
        tx.Commit();
    }

    /// <summary>所有通道完成后汇总状态。部分成功仍可收到结算。</summary>
    internal static void Summarize(MySqlConnection db, MySqlTransaction tx, long id)
    {
        db.Execute("""
            UPDATE outbox SET status=(SELECT CASE
                WHEN SUM(status IN ('queued','leased'))>0 THEN 'queued'
                WHEN SUM(status='submitted')=COUNT(*) THEN 'submitted'
                WHEN SUM(status='submitted')>0 THEN 'partial'
                WHEN SUM(status='unknown')>0 THEN 'unknown'
                WHEN SUM(status='failed')>0 THEN 'failed'
                WHEN SUM(status='expired')>0 THEN 'expired' ELSE 'skipped' END
            FROM desktop_delivery WHERE message_id=@id) WHERE id=@id
            """, new { id }, tx);
    }

    /// <summary>取消已停用通道、暂停的方向消息或超时任务，已成功的投递状态不会丢失。</summary>
    public static void Cancel(MySqlConnection db, MySqlTransaction tx, DesktopSettings? off = null, bool pause = false, bool expired = false, bool pushPlus = false)
    {
        var now = Engine.Now;
        var filter = expired ? "o.expires<=@now AND (d.channel<>'pushplus' OR d.status<>'leased' OR d.lease_until<=@now)" : pause ? "o.kind='signal'" : pushPlus ? "d.channel='pushplus'" :
            "((d.channel='native' AND @native=0) OR (d.channel='floating' AND @floating=0))";
        var args = new { now, native = off?.Native ?? true, floating = off?.Floating ?? true };
        var ids = db.Query<long>($"""
            SELECT o.id FROM outbox o JOIN desktop_delivery d ON d.message_id=o.id
            WHERE o.status='queued' AND d.status IN ('queued','leased') AND {filter} FOR UPDATE
            """, args, tx).Distinct().ToArray();
        if (ids.Length == 0) return;
        db.Execute($"""
            UPDATE desktop_delivery d JOIN outbox o ON o.id=d.message_id SET d.updated=@now,d.status=@status,
            d.result=@result WHERE d.message_id IN @ids AND d.status IN ('queued','leased') AND {filter}
            """, new { now, args.native, args.floating, ids, status = expired ? "expired" : "skipped", result = expired ? "已过期" : "已停用或暂停" }, tx);
        foreach (var id in ids) Summarize(db, tx, id);
    }
}
