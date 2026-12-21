namespace SignalLab;

/// <summary>将最高级别和首个命中组放在提醒首行，其他版本仅作同窗说明。</summary>
public static class R2Notice
{
    /// <summary>不把后台信号的历史胜率解释为本次置信度。各渠道共用相同的文字和到期时间。</summary>
    public static (string Title, string Body) Compose(Frame frame, IReadOnlyList<Hit> hits, R2Signal main, long expires)
    {
        var kind = main.Delivery == "HIGH" ? "重点提醒" : "普通提醒";
        var primary = hits.Single(h => h.R2?.Code == main.Code);
        var also = hits.Where(h => h.Version != primary.Version && (h.Notify || h.R2?.Delivery == "LOG_ONLY"))
            .Select(h => h.R2?.Code ?? h.Name).ToArray();
        var source = main.Primary switch
        {
            "V2_CORE" => "精选条件", "D_RANGE" => "震荡放量", "J_SPOT" => "现货确认", _ => main.Primary
        };
        var v = frame.Values;
        var detail = main.Primary == "D_RANGE"
            ? $"1h {v["hour"]:0.0000}% · 笔数 {v["trades"]:0.0000} 倍"
            : $"ATR {v["atr"]:0.0000}% · %B {v["boll"]:0.0000} · RSI6 {v["rsi"]:0.00}" +
                (main.Primary == "J_SPOT" ? $" · 现货 {v["spot"]:0.00}%" : "");
        var until = DateTimeOffset.FromUnixTimeMilliseconds(expires).ToOffset(TimeSpan.FromHours(8));
        var title = $"【{kind}】BTCUSDT · 预测{(main.Direction == 1 ? "涨" : "跌")}";
        var body = $"{Engine.Window(frame.Target)} 北京时间 · {primary.Name}（{source}）" +
            (also.Length > 0 ? "\n同时命中 " + string.Join("、", also) : "") +
            $"\nR {v["r"]:0.0000} · {detail}\n有效至 {until:HH:mm:ss} 前 · 永续 K 线方向参考";
        return (title, body);
    }
}
