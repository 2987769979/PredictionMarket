using Dapper;
using MySqlConnector;
namespace SignalLab;

/// <summary>同一策略只有一个生效版本。组合内必须同向，组合间满足任意一组即可。</summary>
public record Policy(bool Paused = false, int Minimum = 1, int[][]? Combos = null, string Mode = "count", int MaxAge = 5, int Ttl = 30, int Daily = 50, int Retries = 3, bool Settle = true, bool Alerts = true, int Cooldown = 60)
{
    /// <summary>校验通知策略及组合引用，防止同一策略重复计票。</summary>
    public void Check(VersionInfo[] versions)
    {
        if (Mode is not ("count" or "combo" or "either") || Minimum is < 1 or > 100 || MaxAge is < 1 or > 60 || Ttl is < 1 or > 300 || Daily is < 0 or > 288 || Retries is < 0 or > 8 || Cooldown is < 0 or > 86400)
            throw new ArgumentException("通知参数超出范围");
        if (Mode != "count" && (Combos == null || Combos.Length == 0)) throw new ArgumentException("请添加至少一个组合");
        foreach (var group in Combos ?? [])
            if (group.Length < 2 || group.Distinct().Count() != group.Length || group.Any(k => versions.All(v => v.Sid != k)))
                throw new ArgumentException("组合至少包括两个不同策略");
    }
    /// <summary>从配置表读取持久化策略。</summary>
    public static Policy Load(MySqlConnection db, MySqlTransaction? tx = null) => db.Get("policy", tx) is string s ? Store.Read<Policy>(s) : new();

    /// <summary>先检查触发资格，再检查参与通知的全部命中方向。冲突也只生成一条通知。</summary>
    public Verdict Decide(Hit[] hits)
    {
        var voters = hits.Where(h => h.Notify).ToArray();
        var up = voters.Where(h => h.Direction is 1 or 2).Select(h => h.Sid).ToHashSet();
        var down = voters.Where(h => h.Direction is -1 or 2).Select(h => h.Sid).ToHashSet();
        bool count = Math.Max(up.Count, down.Count) >= Minimum;
        bool combo = (Combos ?? []).Any(g => g.Length > 0 && (g.All(up.Contains) || g.All(down.Contains)));
        bool pass = Mode switch { "combo" => combo, "either" => count || combo, _ => count };
        return new(pass, up.Count > 0 && down.Count > 0, up.Count > 0 ? "涨" : "跌");
    }
}
public record Hit(int Sid, int Version, int Rev, string Name, int Direction, bool Notify, decimal? Accuracy, int Samples);
public record Verdict(bool Pass, bool Conflict, string Direction);

/// <summary>预留币安钱包只读市场入口，不需要任何交易密钥。</summary>
public interface IReadOnlyMarket
{
    /// <summary>按标的及目标区间查找官方市场，无法确定规则时返回空值。</summary>
    Task<MarketReference?> FindAsync(string symbol, long start, long end, CancellationToken ct);
}
public record MarketReference(string Id, string Rule, decimal? Up, decimal? Down, string? Resolution);

