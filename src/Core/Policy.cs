using Dapper;
using MySqlConnector;
using System.Text.Json.Serialization;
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
        {
            if (group.Length < 2 || group.Distinct().Count() != group.Length || group.Any(k => versions.All(v => v.Sid != k)))
                throw new ArgumentException("组合至少包括两个不同策略");
            var family = versions.Where(v => group.Contains(v.Sid) && v.Rule.R2 != null).ToArray();
            if (family.Any(v => v.Rule.R2!.Delivery == "LOG_ONLY") || family.Select(v => v.Sid).Distinct().Count() > 1)
                throw new ArgumentException("S4 仅记录，同一组合只能选择 V2 或 S3 其中一个");
        }
    }
    /// <summary>从配置表读取持久化策略。</summary>
    public static Policy Load(MySqlConnection db, MySqlTransaction? tx = null) => db.Get("policy", tx) is string s ? Store.Read<Policy>(s) : new();

    /// <summary>先检查触发资格，再检查参与通知的全部命中方向。冲突也只生成一条通知。</summary>
    public Verdict Decide(Hit[] hits)
    {
        var voters = hits.Where(h => h.Notify && h.R2?.Delivery != "LOG_ONLY").ToArray();
        var up = voters.Where(h => h.Direction is 1 or 2).Select(h => h.Sid).ToHashSet();
        var down = voters.Where(h => h.Direction is -1 or 2).Select(h => h.Sid).ToHashSet();
        // 同一窗口内嵌套的 V2、S3 只提供一票。指定组合仍按所选的真实策略 ID 匹配。
        var family = voters.Where(h => h.R2 != null).Select(h => h.Sid).ToHashSet();
        int Votes(HashSet<int> side) => side.Count(id => !family.Contains(id)) + (family.Overlaps(side) ? 1 : 0);
        bool count = Math.Max(Votes(up), Votes(down)) >= Minimum;
        bool combo = (Combos ?? []).Any(g => g.Length > 0 && (g.All(up.Contains) || g.All(down.Contains)));
        bool pass = Mode switch { "combo" => combo, "either" => count || combo, _ => count };
        bool conflict = up.Count > 0 && down.Count > 0;
        var directions = hits.Where(h => h.R2 != null).Select(h => h.Direction).Distinct().ToArray();
        // 旧策略单独冲突仍遵守原规则；涉及新提醒的反向意见只记录，不推送。
        if (directions.Length > 1 || directions.Contains(2) || family.Count > 0 && conflict)
            return new(false, true, "冲突");
        return new(pass, conflict, up.Count > 0 ? "涨" : "跌");
    }
}
public record Hit(int Sid, int Version, int Rev, string Name, int Direction, bool Notify, decimal? Accuracy, int Samples,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] R2Signal? R2 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KCode = null);
public record Verdict(bool Pass, bool Conflict, string Direction);

