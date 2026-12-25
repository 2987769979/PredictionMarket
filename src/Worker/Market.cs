using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SignalLab;

/// <summary>币安公开数据适配器，两个独立收盘流配合 REST 缺口修复。</summary>
public sealed class Market(ILogger<Market> logger) : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private const string Futures = "https://fapi.binance.com";
    private const string Spot = "https://api.binance.com";
    private static readonly Dictionary<string, long> LastError = [];
    /// <summary>各采集通道彼此隔离。网络不可用时继续运行本地任务。</summary>
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(
        Stream("F", "wss://fstream.binance.com/market/ws/btcusdt@kline_5m", ct),
        Stream("S", "wss://stream.binance.com:443/ws/btcusdt@kline_5m", ct),
        Repair("F", ct), Repair("S", ct), Metrics(ct), Clock(ct));

    /// <summary>合并高频异常，在日志和健康提醒中只保留简短原因。</summary>
    private void Fault(string channel, Exception e)
    {
        lock (LastError)
        {
            if (Engine.Now - LastError.GetValueOrDefault(channel) < 300000) return;
            LastError[channel] = Engine.Now;
        }
        logger.LogWarning(e, "数据通道 {Channel} 重试", channel);
        try
        {
            using var db = Store.Open();
            var reason = channel + " · " + e.Message.Split('\n')[0];
            if (reason.Length > 220) reason = reason[..220];
            db.Log("异常", reason);
            if (Policy.Load(db).Alerts) QueueStore.Enqueue(db, null, "health", Engine.Floor(Engine.Now), Engine.Now + 300000, "Signal Lab · 数据源异常", reason);
        }
        catch (Exception ex) { logger.LogError(ex, "写入告警失败"); }
    }

    /// <summary>解析交易所字符串数值，保留原始精度。</summary>
    private static decimal D(JsonElement el) => decimal.Parse(el.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    private static decimal? Quote(JsonElement el) =>
        decimal.TryParse(el.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var q) && q >= 0 ? q : null;
    /// <summary>使用最终收盘标记过滤流式数据，任何断线都执行有界退避。</summary>
    private async Task Stream(string venue, string address, CancellationToken ct)
    {
        int retry = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.Proxy = HttpClient.DefaultProxy;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(15000);
                await socket.ConnectAsync(new Uri(address), deadline.Token);
                var buffer = new byte[16384];
                long last = 0;
                while (socket.State == WebSocketState.Open)
                {
                    int len = 0;
                    WebSocketReceiveResult result;
                    deadline.CancelAfter(30000);
                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, len, buffer.Length - len), deadline.Token);
                        if (result.MessageType == WebSocketMessageType.Close) throw new IOException("服务器关闭行情连接");
                        len += result.Count;
                        if (len >= buffer.Length) throw new IOException("行情消息超出限制");
                    } while (!result.EndOfMessage);
                    using var doc = JsonDocument.Parse(buffer.AsMemory(0, len));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("k", out var k)) continue;
                    // 两个流都只接受配置中的 BTCUSDT 5 分钟 K 线。
                    if (k.GetProperty("s").GetString() != Engine.Symbol || k.GetProperty("i").GetString() != "5m") continue;
                    var now = Engine.Now;
                    var closed = k.GetProperty("x").GetBoolean();
                    if (!closed && now - last < 4000) continue;
                    using var db = Store.Open();
                    if (closed) db.WriteBars([new Bar{Venue=venue,T=k.GetProperty("t").GetInt64(),
                        O=D(k.GetProperty("o")),H=D(k.GetProperty("h")),L=D(k.GetProperty("l")),C=D(k.GetProperty("c")),
                        Volume=k.TryGetProperty("q", out var q) ? Quote(q) : null,Buy=D(k.GetProperty("Q")),Trades=k.GetProperty("n").GetInt64(),Received=now,Source="ws"}]);
                    db.Put("stream" + venue, Store.Pack(new { now, price = D(k.GetProperty("c")), eventTime = root.GetProperty("E").GetInt64() }));
                    last = now; retry = 1;
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { Fault(venue + " WebSocket", e); }
            await Task.Delay(retry * 1000, ct); retry = Math.Min(60, retry * 2);
        }
    }

    /// <summary>按开盘时间分页回补；最早一次自动加载 30 天和预热数据，此后补全内部断档。</summary>
    private async Task Repair(string venue, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // 首轮以交易所时间为准，避免系统时钟超前时导入正在形成的柱。
                using (var db = Store.Open())
                {
                    if (!long.TryParse(db.Get("clockAt"), out var checkedAt) || Math.Abs(Engine.Now - checkedAt) > 180000 ||
                       !long.TryParse(db.Get("clock"), out var skew) || Math.Abs(skew) > 30000)
                    {
                        await Task.Delay(3000, ct);
                        continue;
                    }
                    Engine.Sync(skew);
                }
                var end = Engine.Floor(Engine.Now);
                long start;
                using (var db = Store.Open())
                {
                    start = db.ExecuteScalar<long?>("""
                        SELECT MIN(t)+@step FROM bars b WHERE b.venue=@venue AND b.period_ms=@step AND b.symbol=@sym
                        AND b.t+@step<@end AND NOT EXISTS (SELECT 1 FROM bars a WHERE a.venue=b.venue AND a.symbol=b.symbol
                        AND a.period_ms=b.period_ms AND a.t=b.t+@step)
                        """, new { step = Engine.Step, venue, sym = Engine.Symbol, end }) ?? end;
                    if (start == end && db.ExecuteScalar<int>("SELECT COUNT(*) FROM bars WHERE venue=@venue AND symbol=@sym AND period_ms=@step", new { step = Engine.Step, venue, sym = Engine.Symbol }) < Engine.Warmup)
                        start = end - (8640L + Engine.Warmup) * Engine.Step;
                }
                var endpoint = venue == "F" ? Futures + "/fapi/v1/klines" : Spot + "/api/v3/klines";
                while (start < end)
                {
                    var until = Math.Min(end, start + 499L * Engine.Step);
                    var url = $"{endpoint}?symbol={Engine.Symbol}&interval=5m&startTime={start}&endTime={until - 1}&limit=499";
                    using var data = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
                    var now = Engine.Now;
                    var items = data.RootElement.EnumerateArray().Where(x => x[0].GetInt64() + Engine.Step <= end && x[6].GetInt64() < now - 500)
                    .Select(x => new Bar { Venue = venue, T = x[0].GetInt64(), O = D(x[1]), H = D(x[2]), L = D(x[3]), C = D(x[4]), Volume = Quote(x[7]), Buy = D(x[10]), Trades = x[8].GetInt64(), Received = now }).ToArray();
                    using var db = Store.Open();
                    db.WriteBars(items); db.Put("rest" + venue, now.ToString());
                    start = until;
                    if (start < end) await Task.Delay(250, ct);
                }
                var ms = Engine.Now % Engine.Step;
                await Task.Delay((int)Math.Min(60000, ms < 5500 ? 1700 : Engine.Step - ms + 800), ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { Fault(venue + " REST", e); await Task.Delay(30000, ct); }
        }
    }
    /// <summary>持仓量与大户仓位按指标时间匹配刚结束的 K 线，策略再滞后一根读取。</summary>
    private async Task Metrics(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var oi in new[] { true, false })
                {
                    var name = oi ? "openInterestHist" : "topLongShortPositionRatio";
                    using var data = JsonDocument.Parse(await Http.GetStringAsync($"{Futures}/futures/data/{name}?symbol={Engine.Symbol}&period=5m&limit=32", ct));
                    using var db = Store.Open();
                    var col = oi ? "oi" : "top_ratio";
                    var values = data.RootElement.EnumerateArray().Select(el => new
                    {
                        t = el.GetProperty("timestamp").GetInt64() - Engine.Step,
                        value = D(el.GetProperty(oi ? "sumOpenInterest" : "longShortRatio")),
                        now = Engine.Now,
                        sym = Engine.Symbol,
                        step = Engine.Step
                    });
                    db.Execute($"UPDATE bars SET {col}=@value,metric_at=@now WHERE symbol=@sym AND period_ms=@step AND venue='F' AND t=@t AND {col} IS NULL", values);
                }
                await Task.Delay(75000, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { Fault("持仓指标", e); await Task.Delay(120000, ct); }
        }
    }

    /// <summary>按请求往返时间中点估算时钟偏差，不修改操作系统时间。</summary>
    private async Task Clock(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var start = Engine.Raw;
                using var data = JsonDocument.Parse(await Http.GetStringAsync(Futures + "/fapi/v1/time", ct));
                var now = Engine.Raw;
                var offset = data.RootElement.GetProperty("serverTime").GetInt64() - (now + start) / 2;
                if (now - start > 4000) throw new IOException("对时请求耗时过长");
                Engine.Sync(offset);
                using var db = Store.Open();
                db.Put("clock", offset.ToString()); db.Put("clockAt", Engine.Now.ToString());
                if (Math.Abs(offset) > 30000) Fault("系统时钟", new Exception($"偏差 {offset} 毫秒，请校时"));
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { Fault("校时", e); }
            await Task.Delay(60000, ct);
        }
    }
}
