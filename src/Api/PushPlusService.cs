using System.Diagnostics;
using Dapper;
using SignalLab;

/// <summary>控制台后台投递一对一微信消息，无需保持浏览器页面或 Windows 托盘打开。</summary>
sealed class PushPlusService(ILogger<PushPlusService> logger) : BackgroundService
{
    /// <summary>固定 HTTPS 目标并禁用重定向，避免把令牌转发到其他站点。</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        { MaxResponseContentBufferSize = 65536 };
        var sender = new PushPlusClient(http);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var busy = await ProcessOne(sender, stoppingToken);
                await Task.Delay(busy ? 200 : 1000, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // 即使第三方返回了敏感信息，也只记录异常类型，不写入请求正文或响应。
                logger.LogWarning("微信投递暂时不可用，异常类型 {Type}", e.GetType().Name);
                await Task.Delay(5000, stoppingToken);
            }
        }
    }

    /// <summary>单次消费独立租约，网络请求期间不占用数据库事务。</summary>
    internal static async Task<bool> ProcessOne(PushPlusClient sender, CancellationToken ct)
    {
        DesktopMessage? message;
        PushPlusSettings options;
        Policy policy;
        using (var db = Store.Open())
        {
            if (long.TryParse(db.Get("clock"), out var offset)) Engine.Sync(offset);
            message = QueueStore.Claim(db, pushPlus: true);
            if (message == null) return false;
            options = PushPlusSettings.Load(db);
            policy = Policy.Load(db);
            // 若修改或移除令牌已撤销本次租约，绝不把旧任务发到新账号。
            if (db.ExecuteScalar<int>("""
                SELECT COUNT(*) FROM desktop_delivery WHERE message_id=@id AND channel='pushplus'
                  AND status='leased' AND attempts=@attempt
                """, new { message.Id, message.Attempt }) == 0) return true;
        }

        var watch = Stopwatch.StartNew();
        var result = message.Permitted(policy)
            ? await sender.SendAsync(message, options, ct)
            : new PushResult("skipped", "该类通知已暂停或关闭");
        using var output = Store.Open();
        QueueStore.Complete(output, message, result.Status, result.Detail, (int)watch.ElapsedMilliseconds,
            result.Retry ? policy.Retries : 0);
        if (result.Suspend)
        {
            using var tx = output.BeginTransaction();
            var current = PushPlusSettings.Load(output, tx, editing: true);
            // 无效令牌、未实名或平台限额时暂停自动发送；旧请求不得停用用户刚更新的新令牌。
            if (current.Cipher == options.Cipher)
                new PushPlusSettings { Cipher = current.Cipher, Warning = result.Detail }.Save(output, tx);
            tx.Commit();
        }
        return true;
    }
}
