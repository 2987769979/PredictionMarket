namespace SignalLab;

public record KSignal(int Version, string Code, int? Direction, bool Subscribed, string? Reason);
public record KWindow(string Level, KSignal[] Signals);

/// <summary>只在投递前合并。即使有冲突，原始方向仍保留，已有策略照常投票。</summary>
public static class KNotice
{
    public static KWindow? Inspect(IEnumerable<VersionInfo> active, Frame frame, IReadOnlyList<Hit> existing, bool live)
    {
        var signals = active.Where(v => v.Rule.Btc5K != null).Select(v =>
        {
            var code = v.Rule.Btc5K!.Code;
            int? direction = v.Rule.Predict(frame);
            string? reason = direction switch
            {
                null when code == "RUN3_Q" && frame.Values.ContainsKey("BACK") => "报价成交额不可用",
                null => "永续行情不可用",
                0 when code == "FIRST_K" && frame.Values["K"] != 0 => "连续同向 K",
                0 => "未触发",
                _ when !v.Notify => "仅记录",
                _ when !live => "补数仅记录",
                _ => null
            };
            return new KSignal(v.Id, code, direction, v.Notify, reason);
        }).ToArray();
        if (signals.Length == 0) return null;
        var voters = signals.Where(s => s.Reason == null).ToArray();
        if (voters.Length == 0)
            return new(signals.All(s => s.Direction is 0 or null) ? "NONE" : live ? "LOG_ONLY" : "REPLAY", signals);
        var side = voters[0].Direction;
        if (voters.Any(s => s.Direction != side) || existing.Any(h => h.Notify && h.Direction != side))
            return new("CONFLICT", signals.Select(s => s.Reason == null ? s with { Reason = "方向冲突" } : s).ToArray());
        return new("READY", signals);
    }

    public static string Explanation(Frame frame)
    {
        var v = frame.Values;
        if (v["K"] == 0) return "";
        var side = v["BACK"] == 1 ? "跌破前低后收回" : "突破前高后收回";
        var source = v["K_BOTH"] != 0 ? "A、B 均同向" : v["R_B"] != 0 ? "A 同向" : "B 同向";
        return $"{side}，{source}";
    }
}
