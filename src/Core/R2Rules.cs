using System.Text.Json;

namespace SignalLab;

/// <summary>固定版本的规则身份随策略定义一起冻结，不能靠名称识别，也不把同名自建策略纳入分流。</summary>
public record R2Spec(string RuleSet, int Version, string Code, string[] AnyOf, string Delivery);

/// <summary>快照保留两个市场的准入结果。零标准差、零历史平均笔数只关闭对应分支。</summary>
public record R2Inputs(bool Futures, bool Spot);

/// <summary>单策略方向和全部命中组，顺序即 JSON 中的优先级。通知开关不参与方向计算。</summary>
public record R2Signal(string Code, string Delivery, int? Direction, string[] Groups, bool Notify)
{
    public string? Primary => Groups.FirstOrDefault();
}

/// <summary>同一期的互斥提醒级别，保留未触发、关闭通知与数据异常的区别。</summary>
public record R2Window(string Level, int? Direction, bool RequiresSpot, R2Signal[] Signals)
{
    public R2Signal? Main => Signals.FirstOrDefault(s => s.Notify && s.Direction is 1 or -1 && s.Delivery == Level);
}

/// <summary>将验收包配置编译成现有条件树。回测、参数对比、诊断和实时决策共用同一个判定入口。</summary>
public static class R2Rules
{
    private record Group(string Join, JsonElement[][] Up, JsonElement[][] Down);
    private record Strategy(string[] AnyOf, string Delivery);
    private record Config(string RuleSet, int Version, string Symbol, string Period, int TtlSeconds,
        Dictionary<string, Group> Groups, Dictionary<string, Strategy> Strategies);

    private static readonly Dictionary<string,string> Fields = new()
    {
        ["主动买卖比"]="r", ["ATR %"]="atr", ["BOLL %B"]="boll", ["RSI(6)"]="rsi",
        ["1小时涨跌幅 %"]="hour", ["成交笔数倍率"]="trades", ["现货主动净额占比 %"]="spot"
    };

    /// <summary>只接受开发说明中的字段，防止拼写错误被静默当作缺数据。</summary>
    public static string Field(string name) => Fields.TryGetValue(name, out var key) ? key :
        throw new InvalidDataException($"未知 BTC5-R2 指标 {name}");

    private static readonly Config Source = Load();
    public static int DefaultTtl => Source.TtlSeconds;

    /// <summary>读取随程序发布的固定规则集，限制交易对、周期与分流角色。</summary>
    private static Config Load()
    {
        using var input = typeof(R2Rules).Assembly.GetManifestResourceStream("BTC5-R2.json")!;
        var cfg = JsonSerializer.Deserialize<Config>(input, Store.Json)!;
        if (cfg.RuleSet != "BTC5-R2" || cfg.Version != 1 || cfg.Symbol != Engine.Symbol || cfg.Period != "5m" ||
            cfg.TtlSeconds is < 1 or > 300 || cfg.Strategies.Count != 3 || cfg.Groups.Count != 4 ||
            cfg.Strategies["V2"].Delivery != "HIGH" || cfg.Strategies["S3"].Delivery != "NORMAL" ||
            cfg.Strategies["S4"].Delivery != "LOG_ONLY") throw new InvalidDataException("BTC5-R2 配置不完整");
        return cfg;
    }

    /// <summary>每个组均为 AND，顶层 any 按引用顺序保留组名。每次创建独立实例供写入不可变版本。</summary>
    public static Rule[] Templates()
    {
        Node Leaf(JsonElement[] row)
        {
            if (row.Length != 3 || row[1].GetString() is not ("<" or ">" or "<=" or ">="))
                throw new InvalidDataException("BTC5-R2 比较条件不合法");
            return new(row[1].GetString()!, Field(row[0].GetString()!), row[2].GetDecimal());
        }
        Node Side(string[] names, bool up) => new("any", Children: names.Select(name =>
        {
            if (!Source.Groups.TryGetValue(name, out var group) || group.Join != "AND")
                throw new InvalidDataException($"无法识别的条件组 {name}");
            return new Node("all", name, Children: (up ? group.Up : group.Down).Select(Leaf).ToArray());
        }).ToArray());

        return Source.Strategies.Select(pair =>
        {
            var name = pair.Key switch { "V2" => "精选版", "S3" => "三路合并", "S4" => "原版扩展",
                _ => throw new InvalidDataException("未知策略") };
            var ids = pair.Value.AnyOf;
            if (ids.Distinct().Count() != ids.Length) throw new InvalidDataException("重复引用条件组");
            var rule = new Rule(pair.Key + " · " + name, "全部", Side(ids, true), Side(ids, false),
                new(Source.RuleSet, Source.Version, pair.Key, [.. ids], pair.Value.Delivery));
            rule.Check();
            return rule;
        }).ToArray();
    }

    /// <summary>只运行 V2 时无须现货。三套共同评估时，使用同一根已到达的现货和永续收盘数据。</summary>
    public static bool NeedsSpot(IEnumerable<Rule> rules) => rules.Any(r => r.R2?.AnyOf.Contains("J_SPOT") == true);

    /// <summary>严格检查必需数据。旧快照没有原始校验标记时，仅能按当时保存的指标判断。</summary>
    public static bool Ready(Frame f, bool spot)
    {
        var v = f.Values;
        return f.Inputs?.Futures != false && v.GetValueOrDefault("r") >= 0 && v.GetValueOrDefault("atr") >= 0 &&
            v.GetValueOrDefault("rsi") is >= 0 and <= 100 && v.GetValueOrDefault("hour") != null &&
            (!spot || f.Inputs?.Spot != false && v.GetValueOrDefault("spot") is >= -100 and <= 100);
    }

    /// <summary>遍历所有分支，B 或 N 为空时仅忽略所在组。双向同时满足时保留冲突，不能由第一组覆盖。</summary>
    public static R2Signal Evaluate(Rule rule, Frame frame, bool requireSpot = false, bool notify = true)
    {
        var spec = rule.R2 ?? throw new ArgumentException("缺少 BTC5-R2 定义");
        bool enabled = notify && spec.Delivery != "LOG_ONLY";
        if (!Ready(frame, requireSpot || spec.AnyOf.Contains("J_SPOT")))
            return new(spec.Code, spec.Delivery, null, [], enabled);
        var matched = new List<string>();
        bool up = false, down = false;
        for (int i = 0; i < spec.AnyOf.Length; i++)
        {
            bool a = rule.Up.Children![i].Evaluate(frame.Values) == true;
            bool b = rule.Down.Children![i].Evaluate(frame.Values) == true;
            if (a || b) matched.Add(spec.AnyOf[i]);
            up |= a;
            down |= b;
        }
        return new(spec.Code, spec.Delivery, up ? down ? 2 : 1 : down ? -1 : 0, matched.ToArray(), enabled);
    }

    /// <summary>从参与运行的版本生成窗口快照。通知关闭不会移除任何计算分支。</summary>
    public static R2Window? Inspect(IEnumerable<VersionInfo> active, Frame frame)
    {
        var participants = active.Where(v => v.Rule.R2 != null).ToArray();
        if (participants.Length == 0) return null;
        bool spot = NeedsSpot(participants.Select(v => v.Rule));
        return Route(participants.Select(v => Evaluate(v.Rule, frame, spot, v.Notify)).ToArray(), spot);
    }

    /// <summary>先检查所有方向的一致性，再按参与通知的最高等级分流。静默 S4 不会提升通知等级。</summary>
    public static R2Window Route(R2Signal[] signals, bool requireSpot = true)
    {
        var hits = signals.Where(s => s.Direction is not (0 or null)).ToArray();
        if (hits.Any(s => s.Direction == 2) || hits.Select(s => s.Direction).Distinct().Count() > 1)
            return new("CONFLICT", 2, requireSpot, signals);
        if (signals.Any(s => s.Direction == null)) return new("INVALID", null, requireSpot, signals);
        if (hits.Length == 0) return new("NONE", 0, requireSpot, signals);
        string level = hits.Any(s => s.Notify && s.Delivery == "HIGH") ? "HIGH" :
            hits.Any(s => s.Notify && s.Delivery == "NORMAL") ? "NORMAL" :
            hits.All(s => s.Delivery == "LOG_ONLY") ? "LOG_ONLY" : "MUTED";
        return new(level, hits[0].Direction, requireSpot, signals);
    }

    /// <summary>取配置有效期、目标结束和可用市场截止的最早时刻，发送端沿用同一绝对时间。</summary>
    public static long Expires(long start, int ttl, long? cutoff = null) =>
        Math.Min(start + Math.Min(Engine.Step, ttl * 1000L), cutoff ?? long.MaxValue);

    /// <summary>方向消息有效区间左闭右开，暂停与回放不产生投递。</summary>
    public static bool Eligible(string level, long start, long now, long expires, bool paused) =>
        level is "HIGH" or "NORMAL" && !paused && now >= start && now < expires;
}
