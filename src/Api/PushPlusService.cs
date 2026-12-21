using System.Diagnostics;
using Dapper;
using SignalLab;

/// <summary>微信发送与查询独立轮询，查询阻塞或退避均不阻塞新的预测。</summary>
sealed class PushPlusService(ILogger<PushPlusService> logger) : BackgroundService
{
    /// <summary>两个消费者各自复用专属连接池，退出时等待所有后台任务结束。</summary>
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(Run(false, ct), Run(true, ct));

    /// <summary>在任务之间应用线路和密钥变更，网络请求期间不占用数据库连接。</summary>
    private async Task Run(bool tracking, CancellationToken ct)
    {
        HttpClient? http = null;
        PushPlusSettings? previous = null;
        PushReceiptClient? receipts = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    PushPlusSettings settings;
                    using (var db = Store.Open())
                    {
                        if (long.TryParse(db.Get("clock"), out var offset)) Engine.Sync(offset);
                        settings = PushPlusSettings.Load(db);
                    }
                    if (settings.Options.Network != previous?.Options.Network || settings.Options.Proxy != previous.Options.Proxy ||
                        previous.Cipher != settings.Cipher || previous.SecretCipher != settings.SecretCipher ||
                        previous.Options.Track != settings.Options.Track)
                    {
                        http?.Dispose();
                        http = new HttpClient(settings.Options.CreateHandler()) { MaxResponseContentBufferSize = 65536 };
                        receipts = new PushReceiptClient(http);
                        previous = settings;
                    }
                    bool busy = tracking
                        ? settings.Options.Track && await CheckOne(receipts!, settings, ct)
                        : settings.Cipher.Length > 0 && await ProcessOne(new PushPlusClient(http!), settings, ct);
                    await Task.Delay(busy ? 200 : tracking ? 2000 : 500, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    logger.LogWarning("微信后台暂时不可用，查询模式 {Tracking}，异常类型 {Type}", tracking, e.GetType().Name);
                    await Task.Delay(3000, ct);
                }
            }
        }
        finally { http?.Dispose(); }
    }

    /// <summary>先核对租约及开关，再按本条消息的策略发送。永久账号错误暂停自动发送，保留高级设置。</summary>
    internal static async Task<bool> ProcessOne(PushPlusClient sender, PushPlusSettings settings, CancellationToken ct)
    {
        DesktopMessage? message;
        Policy policy;
        using (var db = Store.Open())
        {
            message = QueueStore.Claim(db, settings);
            if (message == null) return false;
            policy = Policy.Load(db);
            if (db.ExecuteScalar<int>("""
                SELECT COUNT(*) FROM desktop_delivery WHERE message_id=@id AND channel='pushplus'
                  AND status='leased' AND attempts=@attempt
                """, new { message.Id, message.Attempt }) == 0) return true;
        }
        var watch = Stopwatch.StartNew();
        var result = message.Permitted(policy)
            ? await sender.SendAsync(message, settings, ct)
            : new PushResult("skipped", "该类通知已暂停或关闭");
        using var output = Store.Open();
        QueueStore.CompletePush(output, message, result, (int)watch.ElapsedMilliseconds, settings.Options);
        if (result.Suspend)
        {
            using var tx = output.BeginTransaction();
            var current = PushPlusSettings.Load(output, tx, editing: true);
            if (current.Cipher == settings.Cipher)
                (current with { Enabled = false, Warning = result.Detail }).Save(output, tx);
            tx.Commit();
        }
        return true;
    }

    /// <summary>回执独立于消息时效，查询失败只更新查询历史。</summary>
    private static async Task<bool> CheckOne(PushReceiptClient client, PushPlusSettings settings, CancellationToken ct)
    {
        PendingReceipt? item;
        using (var db = Store.Open()) item = PendingReceipt.Claim(db, settings);
        if (item == null) return false;
        var watch = Stopwatch.StartNew();
        var result = await client.QueryAsync(settings, item.Code, ct);
        using var output = Store.Open();
        item.Finish(output, result, (int)watch.ElapsedMilliseconds);
        return true;
    }
}
