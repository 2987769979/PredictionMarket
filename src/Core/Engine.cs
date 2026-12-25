using System.Text.Json.Serialization;

namespace SignalLab;

/// <summary>每条记录代表一个市场的一根已收盘 K 线。所有时间均为 UTC 毫秒。</summary>
public sealed record Bar
{
    public string Venue { get; init; } = "F";
    public long T { get; init; }
    public decimal O { get; init; }
    public decimal H { get; init; }
    public decimal L { get; init; }
    public decimal C { get; init; }
    public decimal? Volume { get; init; }
    public bool IsClosed { get; init; } = true;
    public decimal Buy { get; init; }
    public long Trades { get; init; }
    public decimal? Oi { get; init; }
    public decimal? TopRatio { get; init; }
    public long Received { get; init; }
    public long? MetricAt { get; init; }
    public string Source { get; init; } = "rest";
}

/// <summary>策略树节点。组节点的操作符为 all 或 any，叶子节点保存指标和比较阈值。</summary>
public sealed record Node(string Op, string Key = "", decimal Value = 0, Node[]? Children = null, decimal? Upper = null)
{
    /// <summary>校验树深度、操作符、区间和可选指标。拒绝空条件组。</summary>
    public void Check(int depth = 0)
    {
        if (depth > 4) throw new ArgumentException("条件组最多嵌套四层");
        if (Op is "all" or "any")
        {
            if (Children is not { Length: > 0 and <= 16 }) throw new ArgumentException("每组需要 1 到 16 个条件");
            foreach (var n in Children) n.Check(depth + 1);
        }
        else if (Children != null || !Engine.Keys.Contains(Key) || Op is not (">" or "<" or ">=" or "<=" or "=" or "between")
            || (Op == "between" && (Upper == null || Upper < Value)))
            throw new ArgumentException("指标或比较范围不合法");
    }

    /// <summary>深度优先列出叶子，参数搜索用相同顺序定位可调阈值。</summary>
    public IEnumerable<Node> Leaves() => Children == null ? [this] : Children.SelectMany(x => x.Leaves());

    /// <summary>三值逻辑保留缺失数据，避免将未获得的行情误判为零。</summary>
    public bool? Evaluate(Dictionary<string, decimal?> values)
    {
        if (Children != null)
        {
            var all = Op == "all";
            bool missing = false;
            foreach (var n in Children)
            {
                var r = n.Evaluate(values);
                if (r == null) missing = true;
                else if (r != all) return !all;
            }
            return missing ? null : all;
        }
        if (!values.TryGetValue(Key, out var v) || v == null) return null;
        return Op switch
        {
            ">" => v > Value,
            "<" => v < Value,
            ">=" => v >= Value,
            "<=" => v <= Value,
            "=" => v == Value,
            "between" => v >= Value && v <= Upper,
            _ => false
        };
    }
}

/// <summary>可保存、回测和发布的完整策略定义。行情分类由上一根收盘时刻决定。</summary>
public sealed record Rule(string Name, string Regime, Node Up, Node Down,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] R2Spec? R2 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KSpec? Btc5K = null)
{
    /// <summary>限制输入规模并检查双向条件。</summary>
    public void Check()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 64 || Regime is not ("全部" or "上涨" or "下跌" or "震荡"))
            throw new ArgumentException("请检查策略名称和行情");
        if (Btc5K != null)
        {
            if (R2 != null || Regime != "全部" || !KRules.IsKnown(Btc5K) ||
                Up != new Node("=", Btc5K.Code, 1) || Down != new Node("=", Btc5K.Code, -1))
                throw new ArgumentException("BTC5-K 固定规则定义无效");
            return;
        }
        Up.Check(); Down.Check();
        if (Up.Leaves().Count() + Down.Leaves().Count() > 64) throw new ArgumentException("最多 64 条条件");
    }

    /// <summary>1 涨、-1 跌、2 双向冲突、0 未命中、null 缺少指标。</summary>
    public int? Predict(Frame f, bool requireSpot = false)
    {
        if (R2 != null) return R2Rules.Evaluate(this, f, requireSpot).Direction;
        if (Regime != "全部" && Regime != f.Regime) return 0;
        var a = Up.Evaluate(f.Values); var b = Down.Evaluate(f.Values);
        if (a == null || b == null) return null;
        return a.Value ? b.Value ? 2 : 1 : b.Value ? -1 : 0;
    }
}

/// <summary>指标版本 1，快照只包含决策时刻能够看到的输入。</summary>
public record Frame(long Target, string Regime, Dictionary<string, decimal?> Values,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] R2Inputs? Inputs = null);

/// <summary>行情、指标、回测和实时预测共用的无状态计算库。</summary>
public static class Engine
{
    public const string Symbol = "BTCUSDT";
    public const int Step = 300000;
    public const int Warmup = 120;
    public static readonly string[] Keys = ["r", "boll", "atr", "rsi", "cvd", "spot", "trades", "oi", "hour", "spot15", "top", "close"];
    private static long offset;
    /// <summary>读取原始系统时钟，仅用于与交易所对时。</summary>
    public static long Raw => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    /// <summary>使用校准后的程序时钟。过大偏差交给异常保护，不调整 Windows。</summary>
    public static long Now => Raw + Interlocked.Read(ref offset);
    /// <summary>交易所偏差超过 30 秒时禁用自动校准。</summary>
    public static void Sync(long ms) => Interlocked.Exchange(ref offset, ms is >= -30000 and <= 30000 ? ms : 0);
    /// <summary>时间向下取齐五分钟窗口。</summary>
    public static long Floor(long time) => time - time % Step;
    /// <summary>展示给国内用户的窗口标签。</summary>
    public static string Window(long t) => DateTimeOffset.FromUnixTimeMilliseconds(t).ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm") + "–" + DateTimeOffset.FromUnixTimeMilliseconds(t + Step).ToOffset(TimeSpan.FromHours(8)).ToString("HH:mm");

    /// <summary>计算上一根闭合后的指标。前 20 根必须连续，现货和 OI 可独立缺失。</summary>
    public static Frame? Calculate(IReadOnlyList<Bar> bars, int i, IReadOnlyDictionary<long, Bar> spot, long at = long.MaxValue)
    {
        if (i < 20) return null;
        var z = bars[i]; var t = z.T;
        // 严格准入仅用于 BTC5-R2。原策略照旧使用各自需要的指标和三值逻辑。
        bool valid = t >= 0 && t % Step == 0 && t + Step <= at && z.Buy >= 0 && z.Buy < z.Volume;
        decimal mean = 0, variance = 0, tr = 0, rise = 0, move = 0, trades = 0;
        decimal? vol = 0, net = 0;
        for (int k = 0; k <= 20; k++)
        {
            var a = bars[i - k];
            if (!a.IsClosed || a.T != t - k * Step || a.Received > at || a.C <= 0) return null;
            valid &= a.Venue == "F" && a.L > 0 && a.L <= a.C && a.C <= a.H && a.Trades >= 0;
            if (k < 20) mean += a.C / 20;
            if (k > 0) trades += a.Trades;
            if (k < 14)
            {
                var prev = bars[i - k - 1].C;
                tr += Math.Max(a.H, prev) - Math.Min(a.L, prev);
                if (k < 6) { rise += Math.Max(0, a.C - prev); move += Math.Abs(a.C - prev); }
            }
            if (k < 12) { vol += a.Volume; net += 2 * a.Buy - a.Volume; }
        }
        for (int k = 0; k < 20; k++) { var diff = bars[i - k].C - mean; variance += diff * diff / 20; }
        decimal? width = variance == 0 ? null : 4 * (decimal)Math.Sqrt((double)variance);
        decimal? sv = 0, sn = 0, single = null;
        for (int k = 0; k < 3; k++)
        {
            if (!spot.TryGetValue(t - k * Step, out var a) || a.Received > at) { sv = null; break; }
            if (k == 0) single = a.Volume == 0 ? null : 100 * (2 * a.Buy - a.Volume) / a.Volume;
            sv += a.Volume; sn += 2 * a.Buy - a.Volume;
        }
        bool synced = spot.TryGetValue(t, out var current) && current.Venue == "S" && current.T == t &&
            current.Received <= at && current.Volume > 0 && current.Buy >= 0 && current.Buy <= current.Volume;
        var hour = 100 * (z.C / bars[i - 12].C - 1);
        var p = bars[i - 1]; var pp = bars[i - 2];
        var sell = z.Volume - z.Buy;
        var values = new Dictionary<string, decimal?>
        {
            ["r"] = sell <= 0 ? null : z.Buy / sell,
            ["boll"] = .5m + (z.C - mean) / width,
            ["upper"] = mean + width / 2,
            ["lower"] = mean - width / 2,
            ["ma"] = mean,
            ["atr"] = 100 * tr / 14 / z.C,
            ["rsi"] = move == 0 ? 50 : 100 * rise / move,
            ["cvd"] = vol == 0 ? null : 100 * net / vol,
            ["spot"] = single,
            ["spot15"] = sv is null or 0 ? null : 100 * sn / sv,
            ["trades"] = trades == 0 ? null : 20 * z.Trades / trades,
            ["hour"] = hour,
            ["close"] = z.C,
            ["oi"] = pp.Oi is > 0 && p.MetricAt <= at && pp.MetricAt <= at ? 100 * (p.Oi - pp.Oi) / pp.Oi : null,
            ["top"] = p.MetricAt <= at ? p.TopRatio : null
        };
        KRules.AddFeatures(bars, i, at, values);
        var regime = KRules.Regime(z.C, bars[i - 12].C) switch { "UP" => "上涨", "DOWN" => "下跌", _ => "震荡" };
        return new(t + Step, regime, values, new R2Inputs(valid, synced));
    }

    /// <summary>从文档建立六个可编辑模板，百分比用百分数表示。</summary>
    public static Rule[] Templates()
    {
        // 封装镜像阈值的两组条件。
        Node All(params Node[] nodes) => new("all", Children: nodes);
        Node Up() => new("<", "r", .5m);
        Node Down() => new(">", "r", 2);
        Node Atr() => new("<", "atr", .2m);
        Node Low() => new("<=", "rsi", 30);
        Node High() => new(">=", "rsi", 70);
        Node Count() => new(">=", "trades", 1.5m);
        return [
            new("A · BOLL + ATR","全部",All(Up(),new("<=","boll",.1m),Atr()),All(Down(),new(">=","boll",.9m),Atr())),
            new("B · RSI + ATR","全部",All(Up(),Low(),Atr()),All(Down(),High(),Atr())),
            new("C · CVD + RSI","全部",All(new(">","cvd",10),Low()),All(new("<","cvd",-10),High())),
            new("D · 现货合约背离","全部",All(Up(),Atr(),new(">","spot",0)),All(Down(),Atr(),new("<","spot",0))),
            new("E · 震荡 + 成交笔数","震荡",All(Up(),Count()),All(Down(),Count())),
            new("原始多空比","全部",All(Up()),All(new Node(">","r",1.8m)))];
    }
}
